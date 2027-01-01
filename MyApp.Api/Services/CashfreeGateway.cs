using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MyApp.Api.Services;

public sealed class CashfreeGateway
{
    private const string ApiVersion = "2023-08-01";
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;

    public CashfreeGateway(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
    }

    public string? WebhookSecret => _configuration["Cashfree:ClientSecret"];

    public bool TryVerifyWebhook(
        string timestamp,
        string rawBody,
        string signature)
    {
        var secret = WebhookSecret;
        if (string.IsNullOrWhiteSpace(secret) ||
            string.IsNullOrWhiteSpace(timestamp) ||
            string.IsNullOrWhiteSpace(signature))
        {
            return false;
        }

        byte[] suppliedSignature;
        try
        {
            suppliedSignature = Convert.FromBase64String(signature);
        }
        catch (FormatException)
        {
            return false;
        }

        var payload = Encoding.UTF8.GetBytes(timestamp + rawBody);
        var expectedSignature = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(secret),
            payload);
        return suppliedSignature.Length == expectedSignature.Length &&
            CryptographicOperations.FixedTimeEquals(
                suppliedSignature,
                expectedSignature);
    }

    public async Task<CashfreeOrderSession> CreateOrGetOrderAsync(
        string orderId,
        decimal amount,
        string customerName,
        string customerPhone,
        CancellationToken cancellationToken)
    {
        using var existingOrder = await SendAsync(
            HttpMethod.Get,
            $"orders/{Uri.EscapeDataString(orderId)}",
            content: null,
            cancellationToken);

        if (existingOrder.StatusCode == HttpStatusCode.OK)
        {
            return ParseOrderSession(existingOrder, orderId, amount);
        }

        if (existingOrder.StatusCode != HttpStatusCode.NotFound)
        {
            throw new CashfreeGatewayException(
                $"Cashfree order lookup failed with status {(int)existingOrder.StatusCode}.");
        }

        var request = new
        {
            order_id = orderId,
            order_amount = amount,
            order_currency = "INR",
            customer_details = new
            {
                customer_id = $"vegzo_{orderId}",
                customer_name = customerName,
                customer_phone = customerPhone
            },
            order_meta = new
            {
                payment_methods = "upi"
            },
            order_note = $"Vegzo order {orderId}"
        };

        using var response = await SendAsync(
            HttpMethod.Post,
            "orders",
            JsonContent.Create(request),
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            using var retry = await SendAsync(
                HttpMethod.Get,
                $"orders/{Uri.EscapeDataString(orderId)}",
                content: null,
                cancellationToken);
            if (retry.StatusCode == HttpStatusCode.OK)
            {
                return ParseOrderSession(retry, orderId, amount);
            }
        }

        if (response.StatusCode != HttpStatusCode.OK &&
            response.StatusCode != HttpStatusCode.Created)
        {
            throw new CashfreeGatewayException(
                $"Cashfree order creation failed with status {(int)response.StatusCode}.");
        }

        return ParseOrderSession(response, orderId, amount);
    }

    public async Task<CashfreeOrderStatus> GetOrderStatusAsync(
        string orderId,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(
            HttpMethod.Get,
            $"orders/{Uri.EscapeDataString(orderId)}",
            content: null,
            cancellationToken);

        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new CashfreeGatewayException(
                $"Cashfree order status lookup failed with status {(int)response.StatusCode}.");
        }

        try
        {
            using var document = await ReadJsonAsync(response, cancellationToken);
            var root = document.RootElement;
            return new CashfreeOrderStatus(
                GetString(root, "order_id"),
                GetString(root, "order_status"),
                GetDecimal(root, "order_amount"),
                GetString(root, "order_currency"));
        }
        catch (JsonException)
        {
            throw new CashfreeGatewayException(
                "Cashfree returned an invalid order status response.");
        }
    }

    public string Environment
    {
        get
        {
            var environment = _configuration["Cashfree:Environment"];
            if (string.Equals(
                    environment,
                    "SANDBOX",
                    StringComparison.OrdinalIgnoreCase))
            {
                return "SANDBOX";
            }
            if (string.Equals(
                    environment,
                    "PRODUCTION",
                    StringComparison.OrdinalIgnoreCase))
            {
                return "PRODUCTION";
            }

            throw new CashfreeConfigurationException(
                "Cashfree environment is not configured correctly.");
        }
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        HttpContent? content,
        CancellationToken cancellationToken)
    {
        var clientId = _configuration["Cashfree:ClientId"];
        var clientSecret = _configuration["Cashfree:ClientSecret"];
        if (string.IsNullOrWhiteSpace(clientId) ||
            string.IsNullOrWhiteSpace(clientSecret))
        {
            throw new CashfreeConfigurationException(
                "Cashfree credentials are not configured.");
        }

        var environment = Environment;
        var baseUrl = environment == "PRODUCTION"
            ? "https://api.cashfree.com/pg/"
            : "https://sandbox.cashfree.com/pg/";
        using var request = new HttpRequestMessage(
            method,
            new Uri(new Uri(baseUrl), path))
        {
            Content = content
        };
        request.Headers.Add("x-client-id", clientId);
        request.Headers.Add("x-client-secret", clientSecret);
        request.Headers.Add("x-api-version", ApiVersion);

        try
        {
            return await _httpClientFactory
                .CreateClient("Cashfree")
                .SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException)
        {
            throw new CashfreeGatewayException(
                "Could not reach Cashfree.");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CashfreeGatewayException(
                "Cashfree request timed out.");
        }
    }

    private static CashfreeOrderSession ParseOrderSession(
        HttpResponseMessage response,
        string expectedOrderId,
        decimal expectedAmount)
    {
        try
        {
            using var document = JsonDocument.Parse(
                response.Content.ReadAsStream());
            var root = document.RootElement;
            var orderId = GetString(root, "order_id");
            var paymentSessionId = GetString(root, "payment_session_id");
            if (string.IsNullOrWhiteSpace(orderId) ||
                orderId != expectedOrderId ||
                string.IsNullOrWhiteSpace(paymentSessionId) ||
                GetDecimal(root, "order_amount") != expectedAmount ||
                !GetString(root, "order_currency").Equals(
                    "INR",
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new CashfreeGatewayException(
                    "Cashfree returned an invalid payment session.");
            }

            return new CashfreeOrderSession(orderId, paymentSessionId);
        }
        catch (JsonException)
        {
            throw new CashfreeGatewayException(
                "Cashfree returned an invalid payment session.");
        }
    }

    private static async Task<JsonDocument> ReadJsonAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken) =>
        await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken);

    private static string GetString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property) &&
        property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? string.Empty
            : string.Empty;

    private static decimal GetDecimal(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var property) &&
            property.TryGetDecimal(out var value))
        {
            return value;
        }

        throw new CashfreeGatewayException(
            $"Cashfree response omitted {propertyName}.");
    }
}

public sealed record CashfreeOrderSession(
    string OrderId,
    string PaymentSessionId);

public sealed record CashfreeOrderStatus(
    string OrderId,
    string Status,
    decimal Amount,
    string Currency);

public sealed class CashfreeConfigurationException(string message)
    : Exception(message);

public sealed class CashfreeGatewayException(string message)
    : Exception(message);
