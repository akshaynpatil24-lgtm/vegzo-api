using System.Data;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MyApp.Api.Models;
using Npgsql;
using NpgsqlTypes;

namespace YourApi.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public sealed class OrdersController : ControllerBase
{
    private const decimal DeliveryCharge = 40m;
    private const decimal FreeDeliveryThreshold = 200m;
    private const decimal HandlingCharge = 5m;

    private readonly IConfiguration _configuration;
    private readonly ILogger<OrdersController> _logger;

    public OrdersController(
        IConfiguration configuration,
        ILogger<OrdersController> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    [HttpPost]
    public async Task<IActionResult> PlaceOrder(
        CreateOrderRequest request,
        CancellationToken cancellationToken)
    {
        var firebaseUid = FirebaseUid;
        if (string.IsNullOrWhiteSpace(firebaseUid))
        {
            return Unauthorized();
        }

        var connectionString = _configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return Problem(
                title: "Database is not configured.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(
                IsolationLevel.Serializable,
                cancellationToken);

            var user = await FindCustomer(
                connection,
                transaction,
                firebaseUid,
                cancellationToken);
            if (user is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return NotFound(new { error = "Customer profile was not found." });
            }

            var previousOrder = await FindOrderByIdempotencyKey(
                connection,
                transaction,
                user.UserId,
                request.IdempotencyKey,
                cancellationToken);
            if (previousOrder is not null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return Ok(previousOrder);
            }

            var address = await FindDefaultAddress(
                connection,
                transaction,
                user.UserId,
                cancellationToken);
            if (address is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return Conflict(new
                {
                    error = "Add a delivery address to your profile before ordering."
                });
            }

            var validatedItems = await ValidateOrderItems(
                connection,
                transaction,
                request.Items,
                cancellationToken);
            if (validatedItems is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return Conflict(new
                {
                    error = "One or more cart items are unavailable. Refresh the products and try again."
                });
            }

            var itemTotal = validatedItems.Sum(
                item => item.unitPrice * item.quantity);
            var coupon = GetEligibleCoupon(request.CouponCode, itemTotal);
            if (!string.IsNullOrWhiteSpace(request.CouponCode) &&
                coupon is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return Conflict(new
                {
                    error = "The coupon is no longer valid for this order."
                });
            }

            var deliveryFee = itemTotal >= FreeDeliveryThreshold
                ? 0m
                : DeliveryCharge;
            var amountToPay = itemTotal
                - (coupon?.Discount ?? 0m)
                + deliveryFee
                + HandlingCharge;
            var orderNumber = CreateOrderNumber();

            long orderId;
            await using (var insertOrder = new NpgsqlCommand(
                """
                INSERT INTO dbo."Orders"
                    ("OrderNumber", "UserId", "AddressId", "CustomerName",
                     "MobileNumber", "DeliveryAddress", "Landmark", "Area",
                     "City", "Pincode", "SubTotal", "DeliveryCharge",
                     "DiscountAmount", "GrandTotal", "CustomerRemarks",
                     "OrderedAt", "IdempotencyKey", "OrderStatus",
                     "PaymentMethod", "PaymentStatus", "HandlingCharge")
                VALUES
                    (@OrderNumber, @UserId, @AddressId, @CustomerName,
                     @MobileNumber, @DeliveryAddress, @Landmark, @Area,
                     @City, @Pincode, @SubTotal, @DeliveryCharge,
                     @DiscountAmount, @GrandTotal, @CustomerRemarks,
                     NOW() AT TIME ZONE 'UTC', @IdempotencyKey, 'Placed',
                     @PaymentMethod, 'Pending', @HandlingCharge)
                RETURNING "OrderId";
                """,
                connection,
                transaction))
            {
                insertOrder.Parameters.Add("@OrderNumber", NpgsqlDbType.Varchar, 40)
                    .Value = orderNumber;
                insertOrder.Parameters.Add("@UserId", NpgsqlDbType.Integer)
                    .Value = user.UserId;
                insertOrder.Parameters.Add("@AddressId", NpgsqlDbType.Integer)
                    .Value = address.AddressId;
                insertOrder.Parameters.Add("@CustomerName", NpgsqlDbType.Varchar, 200)
                    .Value = user.CustomerName;
                insertOrder.Parameters.Add("@MobileNumber", NpgsqlDbType.Varchar, 20)
                    .Value = user.MobileNumber;
                insertOrder.Parameters.Add("@Landmark", NpgsqlDbType.Varchar, 200)
                    .Value = address.Landmark;
                insertOrder.Parameters.Add("@Area", NpgsqlDbType.Varchar, 100)
                    .Value = address.Area;
                insertOrder.Parameters.Add("@City", NpgsqlDbType.Varchar, 100)
                    .Value = address.City;
                insertOrder.Parameters.Add("@Pincode", NpgsqlDbType.Varchar, 10)
                    .Value = address.Pincode;
                insertOrder.Parameters.Add("@IdempotencyKey", NpgsqlDbType.Varchar, 64)
                    .Value = request.IdempotencyKey;
                insertOrder.Parameters.Add("@PaymentMethod", NpgsqlDbType.Varchar, 50)
                    .Value = request.PaymentMethod;
                insertOrder.Parameters.Add("@CustomerRemarks", NpgsqlDbType.Varchar, 1000)
                    .Value = coupon is null
                        ? request.PaymentMethod
                        : $"{request.PaymentMethod}; Coupon {coupon.Code} applied";
                AddMoneyParameter(insertOrder, "@SubTotal", itemTotal);
                AddMoneyParameter(
                    insertOrder,
                    "@DiscountAmount",
                    coupon?.Discount ?? 0m);
                AddMoneyParameter(insertOrder, "@DeliveryCharge", deliveryFee);
                AddMoneyParameter(insertOrder, "@HandlingCharge", HandlingCharge);
                AddMoneyParameter(insertOrder, "@GrandTotal", amountToPay);
                insertOrder.Parameters.Add(
                        "@DeliveryAddress",
                        NpgsqlDbType.Varchar,
                        1000)
                    .Value = address.FullAddress;
                var result = await insertOrder.ExecuteScalarAsync(cancellationToken);
                if (result is null || result is DBNull)
                {
                    throw new InvalidOperationException(
                        "PostgreSQL did not return an order ID.");
                }
                orderId = Convert.ToInt64(result, CultureInfo.InvariantCulture);
            }

            foreach (var item in validatedItems)
            {
                await using var insertItem = new NpgsqlCommand(
                    """
                    INSERT INTO dbo."OrderItems"
                        ("OrderId", "ProductId", "VariantId", "ProductName",
                         "MarathiName", "VariantName", "QuantityValue",
                         "UnitType", "UnitPrice", "Quantity", "LineTotal")
                    VALUES
                        (@OrderId, @ProductId, @VariantId, @ProductName,
                         @MarathiName, @VariantName, @QuantityValue,
                         @UnitType, @UnitPrice, @Quantity, @LineTotal);
                    """,
                    connection,
                    transaction);
                insertItem.Parameters.Add("@OrderId", NpgsqlDbType.Bigint)
                    .Value = orderId;
                insertItem.Parameters.Add("@ProductId", NpgsqlDbType.Bigint)
                    .Value = item.productId;
                insertItem.Parameters.Add("@VariantId", NpgsqlDbType.Bigint)
                    .Value = item.variantId.HasValue
                        ? item.variantId.Value
                        : DBNull.Value;
                insertItem.Parameters.Add("@ProductName", NpgsqlDbType.Varchar, 200)
                    .Value = item.productName;
                insertItem.Parameters.Add("@MarathiName", NpgsqlDbType.Varchar, 200)
                    .Value = item.marathiName is null
                        ? DBNull.Value
                        : item.marathiName;
                insertItem.Parameters.Add("@VariantName", NpgsqlDbType.Varchar, 100)
                    .Value = item.variantName;
                AddMoneyParameter(
                    insertItem,
                    "@QuantityValue",
                    item.quantityValue);
                insertItem.Parameters.Add("@UnitType", NpgsqlDbType.Varchar, 30)
                    .Value = item.unitType;
                AddMoneyParameter(insertItem, "@UnitPrice", item.unitPrice);
                insertItem.Parameters.Add("@Quantity", NpgsqlDbType.Integer)
                    .Value = item.quantity;
                AddMoneyParameter(
                    insertItem,
                    "@LineTotal",
                    item.unitPrice * item.quantity);
                await insertItem.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return StatusCode(
                StatusCodes.Status201Created,
                BuildOrderResponse(
                    orderNumber,
                    "Placed",
                    request.PaymentMethod,
                    "Pending",
                    coupon?.Code,
                    itemTotal,
                    coupon?.Discount ?? 0m,
                    deliveryFee,
                    HandlingCharge,
                    amountToPay,
                    address.FullAddress,
                    DateTime.UtcNow,
                    validatedItems));
        }
        catch (PostgresException exception)
        {
            _logger.LogError(exception, "Failed to place a customer order.");
            return Problem(
                title: "Could not place your order.",
                detail: "Please retry. If the problem continues, contact support.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    [HttpGet("me")]
    public async Task<IActionResult> GetMyOrders(
        CancellationToken cancellationToken)
    {
        var firebaseUid = FirebaseUid;
        if (string.IsNullOrWhiteSpace(firebaseUid))
        {
            return Unauthorized();
        }

        var connectionString = _configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return Problem(
                title: "Database is not configured.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            var user = await FindCustomer(
                connection,
                transaction: null,
                firebaseUid,
                cancellationToken);
            if (user is null)
            {
                return NotFound(new { error = "Customer profile was not found." });
            }

            var orders = new List<OrderData>();
            await using (var command = new NpgsqlCommand(
                """
                SELECT "OrderId", "OrderNumber", COALESCE("OrderStatus", 'Placed'),
                       COALESCE("PaymentMethod", 'Cash/UPI on delivery'),
                       COALESCE("PaymentStatus", 'Pending'), "CustomerRemarks",
                       "SubTotal", "DiscountAmount", "DeliveryCharge",
                       "HandlingCharge", "GrandTotal", "DeliveryAddress",
                       "OrderedAt"
                FROM dbo."Orders"
                WHERE "UserId" = @UserId
                ORDER BY "OrderedAt" DESC, "OrderId" DESC;
                """,
                connection))
            {
                command.Parameters.Add("@UserId", NpgsqlDbType.Integer)
                    .Value = user.UserId;
                await using var reader = await command.ExecuteReaderAsync(
                    cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    orders.Add(new OrderData(
                        Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.GetString(4),
                        ReadCouponCode(reader.IsDBNull(5) ? null : reader.GetString(5)),
                        reader.GetDecimal(6),
                        reader.GetDecimal(7),
                        reader.GetDecimal(8),
                        reader.GetDecimal(9),
                        reader.GetDecimal(10),
                        reader.GetString(11),
                        reader.GetDateTime(12),
                        []));
                }
            }

            if (orders.Count == 0)
            {
                return Ok(Array.Empty<object>());
            }

            await using (var command = new NpgsqlCommand(
                """
                SELECT "OrderId", "ProductId", "VariantId", "ProductName",
                       "MarathiName", "VariantName", "QuantityValue",
                       "UnitType", "UnitPrice", "Quantity", "LineTotal"
                FROM dbo."OrderItems"
                WHERE "OrderId" = ANY(@OrderIds)
                ORDER BY "OrderItemId";
                """,
                connection))
            {
                command.Parameters.Add("@OrderIds", NpgsqlDbType.Array | NpgsqlDbType.Bigint)
                    .Value = orders.Select(order => order.Id).ToArray();
                await using var reader = await command.ExecuteReaderAsync(
                    cancellationToken);
                var itemsByOrder = orders.ToDictionary(
                    order => order.Id,
                    _ => new List<OrderItemData>());
                while (await reader.ReadAsync(cancellationToken))
                {
                    var item = new OrderItemData(
                        reader.GetInt64(1),
                        reader.IsDBNull(2) ? null : reader.GetInt64(2),
                        reader.GetString(3),
                        reader.IsDBNull(4) ? null : reader.GetString(4),
                        reader.GetString(5),
                        reader.GetDecimal(6),
                        reader.GetString(7),
                        WeightInGrams(reader.GetDecimal(6), reader.GetString(7)),
                        reader.GetDecimal(8),
                        reader.GetInt32(9),
                        reader.GetDecimal(10));
                    itemsByOrder[
                        Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture)
                    ].Add(item);
                }

                orders = orders
                    .Select(order => order with
                    {
                        Items = itemsByOrder[order.Id]
                    })
                    .ToList();
            }

            return Ok(orders.Select(order => BuildOrderResponse(
                order.OrderNumber,
                order.Status,
                order.PaymentMethod,
                order.PaymentStatus,
                order.CouponCode,
                order.ItemTotal,
                order.DiscountAmount,
                order.DeliveryFee,
                order.HandlingFee,
                order.AmountToPay,
                order.DeliveryAddress,
                order.CreatedAt,
                order.Items)));
        }
        catch (PostgresException exception)
        {
            _logger.LogError(exception, "Failed to load customer orders.");
            return Problem(
                title: "Could not load your orders.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private async Task<CustomerData?> FindCustomer(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string firebaseUid,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT "UserId", "FullName", "MobileNumber"
            FROM dbo."Users"
            WHERE "FirebaseUid" = @FirebaseUid
              AND "IsActive" = TRUE;
            """,
            connection,
            transaction);
        command.Parameters.Add("@FirebaseUid", NpgsqlDbType.Varchar, 128)
            .Value = firebaseUid;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new CustomerData(
            Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture),
            reader.GetString(1),
            reader.GetString(2));
    }

    private static async Task<object?> FindOrderByIdempotencyKey(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        int userId,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        OrderData? order = null;
        await using (var command = new NpgsqlCommand(
            """
            SELECT "OrderId", "OrderNumber", COALESCE("OrderStatus", 'Placed'),
                   COALESCE("PaymentMethod", 'Cash/UPI on delivery'),
                   COALESCE("PaymentStatus", 'Pending'), "CustomerRemarks",
                   "SubTotal", "DiscountAmount", "DeliveryCharge",
                   "HandlingCharge", "GrandTotal", "DeliveryAddress",
                   "OrderedAt"
            FROM dbo."Orders"
            WHERE "UserId" = @UserId
              AND "IdempotencyKey" = @IdempotencyKey;
            """,
            connection,
            transaction))
        {
            command.Parameters.Add("@UserId", NpgsqlDbType.Integer).Value = userId;
            command.Parameters.Add("@IdempotencyKey", NpgsqlDbType.Varchar, 64)
                .Value = idempotencyKey;
            await using var reader = await command.ExecuteReaderAsync(
                cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                order = new OrderData(
                    Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    ReadCouponCode(reader.IsDBNull(5) ? null : reader.GetString(5)),
                    reader.GetDecimal(6),
                    reader.GetDecimal(7),
                    reader.GetDecimal(8),
                    reader.GetDecimal(9),
                    reader.GetDecimal(10),
                    reader.GetString(11),
                    reader.GetDateTime(12),
                    []);
            }
        }

        if (order is null)
        {
            return null;
        }

        var items = new List<OrderItemData>();
        await using (var command = new NpgsqlCommand(
            """
            SELECT "ProductId", "VariantId", "ProductName", "MarathiName",
                   "VariantName", "QuantityValue", "UnitType", "UnitPrice",
                   "Quantity", "LineTotal"
            FROM dbo."OrderItems"
            WHERE "OrderId" = @OrderId
            ORDER BY "OrderItemId";
            """,
            connection,
            transaction))
        {
            command.Parameters.Add("@OrderId", NpgsqlDbType.Bigint)
                .Value = order.Id;
            await using var reader = await command.ExecuteReaderAsync(
                cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                items.Add(new OrderItemData(
                    Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
                    reader.IsDBNull(1)
                        ? null
                        : Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetString(4),
                    reader.GetDecimal(5),
                    reader.GetString(6),
                    WeightInGrams(reader.GetDecimal(5), reader.GetString(6)),
                    reader.GetDecimal(7),
                    reader.GetInt32(8),
                    reader.GetDecimal(9)));
            }
        }

        return BuildOrderResponse(
            order.OrderNumber,
            order.Status,
            order.PaymentMethod,
            order.PaymentStatus,
            order.CouponCode,
            order.ItemTotal,
            order.DiscountAmount,
            order.DeliveryFee,
            order.HandlingFee,
            order.AmountToPay,
            order.DeliveryAddress,
            order.CreatedAt,
            items);
    }

    private static async Task<DeliveryAddressData?> FindDefaultAddress(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        int userId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT "AddressId", "FullAddress", "Landmark", "Area", "City",
                   "Pincode"
            FROM dbo."UserAddresses"
            WHERE "UserId" = @UserId
              AND "IsActive" = TRUE
            ORDER BY "IsDefault" DESC, "AddressId" DESC
            LIMIT 1;
            """,
            connection,
            transaction);
        command.Parameters.Add("@UserId", NpgsqlDbType.Integer).Value = userId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new DeliveryAddressData(
            Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture),
            reader.GetString(1),
            reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
            reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
            reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
            reader.IsDBNull(5) ? string.Empty : reader.GetString(5));
    }

    private static async Task<List<OrderItemData>?> ValidateOrderItems(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyCollection<CreateOrderItemRequest> requestedItems,
        CancellationToken cancellationToken)
    {
        var items = new List<OrderItemData>(requestedItems.Count);
        foreach (var requested in requestedItems)
        {
            const string query =
                """
                SELECT p."ProductId", p."ProductName", p."MarathiName",
                       v."VariantId", v."VariantName", v."QuantityValue",
                       v."UnitType", v."WeightInGrams", v."Price"
                FROM dbo."Products" AS p
                INNER JOIN dbo."ProductVariants" AS v
                    ON v."ProductId" = p."ProductId"
                WHERE p."ProductId" = @ProductId
                  AND p."IsAvailable" = TRUE
                  AND v."IsAvailable" = TRUE
                  AND (@VariantId IS NULL OR v."VariantId" = @VariantId)
                ORDER BY v."DisplayOrder", v."VariantId"
                LIMIT 1;
                """;
            await using var command = new NpgsqlCommand(
                query,
                connection,
                transaction);
            command.Parameters.Add("@ProductId", NpgsqlDbType.Bigint)
                .Value = requested.ProductId;
            command.Parameters.Add("@VariantId", NpgsqlDbType.Bigint)
                .Value = requested.VariantId.HasValue
                    ? requested.VariantId.Value
                    : DBNull.Value;
            await using var reader = await command.ExecuteReaderAsync(
                cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            items.Add(new OrderItemData(
                reader.GetInt64(0),
                reader.GetInt64(3),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetString(4),
                reader.GetDecimal(5),
                reader.GetString(6),
                reader.GetInt32(7),
                reader.GetDecimal(8),
                requested.Quantity,
                reader.GetDecimal(8) * requested.Quantity));
        }
        return items;
    }

    private static CouponData? GetEligibleCoupon(
        string? requestedCode,
        decimal itemTotal)
    {
        if (string.IsNullOrWhiteSpace(requestedCode))
        {
            return null;
        }

        var code = requestedCode.Trim().ToUpperInvariant();
        return code switch
        {
            "OFFERMAX50" when itemTotal >= 700m => new(code, 50m),
            "OFFERPRO100" when itemTotal >= 1500m => new(code, 100m),
            _ => null
        };
    }

    private static string CreateOrderNumber()
    {
        var date = DateTime.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        return $"VZ-{date}-{suffix}";
    }

    private static int WeightInGrams(decimal quantityValue, string unitType)
    {
        return unitType.Trim().ToLowerInvariant() switch
        {
            "kg" or "kilogram" or "kilograms" =>
                (int)decimal.Round(quantityValue * 1000m),
            "g" or "gram" or "grams" => (int)decimal.Round(quantityValue),
            _ => 0
        };
    }

    private static string? ReadCouponCode(string? remarks)
    {
        const string marker = "Coupon ";
        var markerIndex = remarks?.IndexOf(
            marker,
            StringComparison.OrdinalIgnoreCase) ?? -1;
        if (markerIndex < 0)
        {
            return null;
        }

        var start = markerIndex + marker.Length;
        var end = remarks!.IndexOf(' ', start);
        return end < 0 ? remarks[start..] : remarks[start..end];
    }

    private static void AddMoneyParameter(
        NpgsqlCommand command,
        string name,
        decimal value)
    {
        command.Parameters.Add(name, NpgsqlDbType.Numeric).Value = value;
    }

    private static object BuildOrderResponse(
        string orderNumber,
        string status,
        string paymentMethod,
        string paymentStatus,
        string? couponCode,
        decimal itemTotal,
        decimal discountAmount,
        decimal deliveryFee,
        decimal handlingFee,
        decimal amountToPay,
        string deliveryAddress,
        DateTime createdAt,
        IReadOnlyCollection<OrderItemData> items) =>
        new
        {
            orderNumber,
            status,
            paymentMethod,
            paymentStatus,
            couponCode,
            itemTotal,
            discountAmount,
            deliveryFee,
            handlingFee,
            amountToPay,
            deliveryAddress,
            createdAt,
            items = items.Select(item => new
            {
                item.productId,
                item.variantId,
                item.productName,
                item.marathiName,
                item.variantName,
                item.weightInGrams,
                item.quantityValue,
                item.unitType,
                item.unitPrice,
                item.quantity,
                item.lineTotal
            })
        };

    private string? FirebaseUid =>
        User.FindFirst("user_id")?.Value ??
        User.FindFirst("sub")?.Value ??
        User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

    private sealed record CouponData(string Code, decimal Discount);

    private sealed record CustomerData(
        int UserId,
        string CustomerName,
        string MobileNumber);

    private sealed record DeliveryAddressData(
        int AddressId,
        string FullAddress,
        string Landmark,
        string Area,
        string City,
        string Pincode);

    private sealed record OrderItemData(
        long productId,
        long? variantId,
        string productName,
        string? marathiName,
        string variantName,
        decimal quantityValue,
        string unitType,
        int weightInGrams,
        decimal unitPrice,
        int quantity,
        decimal lineTotal);

    private sealed record OrderData(
        long Id,
        string OrderNumber,
        string Status,
        string PaymentMethod,
        string PaymentStatus,
        string? CouponCode,
        decimal ItemTotal,
        decimal DiscountAmount,
        decimal DeliveryFee,
        decimal HandlingFee,
        decimal AmountToPay,
        string DeliveryAddress,
        DateTime CreatedAt,
        IReadOnlyCollection<OrderItemData> Items);
}
