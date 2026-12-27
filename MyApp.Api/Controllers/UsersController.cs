using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;
using System.Data;
using MyApp.Api.Models;
using System.Security.Claims;

namespace YourApi.Controllers;

[ApiController]
[Route("api/[controller]")]
[Microsoft.AspNetCore.Authorization.Authorize]
public sealed class UsersController : ControllerBase
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<UsersController> _logger;

    public UsersController(
        IConfiguration configuration,
        ILogger<UsersController> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    [HttpPost]
    public async Task<IActionResult> Save(
        SaveUserProfileRequest request,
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
                detail: "Configure the Default PostgreSQL connection string.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var firstName = request.FirstName.Trim();
        var lastName = request.LastName?.Trim();
        var mobile = request.MobileNumber.Trim();
        var area = request.Area.Trim();
        var society = request.SocietyName.Trim();
        var wing = request.WingName?.Trim();
        var flat = request.FlatNo?.Trim();

        var fullName = string.IsNullOrWhiteSpace(lastName)
            ? firstName
            : $"{firstName} {lastName}";

        var addressParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(flat))
        {
            addressParts.Add($"Flat {flat}");
        }
        if (!string.IsNullOrWhiteSpace(wing))
        {
            addressParts.Add($"Wing {wing}");
        }
        addressParts.Add(society);
        if (!string.IsNullOrWhiteSpace(request.Address))
        {
            addressParts.Add(request.Address.Trim());
        }
        var fullAddress = string.Join(", ", addressParts);

        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);

            await using var transaction =
                await connection.BeginTransactionAsync(
                    IsolationLevel.Serializable,
                    cancellationToken);

            await using (var checkUser = new NpgsqlCommand(
                """
                SELECT "UserId"
                FROM dbo."Users"
                WHERE "MobileNumber" = @MobileNumber
                   OR "FirebaseUid" = @FirebaseUid
                FOR UPDATE;
                """,
                connection,
                transaction))
            {
                checkUser.Parameters.Add("@MobileNumber", NpgsqlDbType.Varchar, 20).Value = mobile;
                checkUser.Parameters.Add("@FirebaseUid", NpgsqlDbType.Varchar, 128).Value = firebaseUid;

                var existingUser = await checkUser.ExecuteScalarAsync(cancellationToken);

                if (existingUser is not null && existingUser is not DBNull)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return Conflict(new
                    {
                        error = "An account already exists for this mobile number."
                    });
                }
            }

            int userId;

            await using (var insertUser = new NpgsqlCommand(
                """
                INSERT INTO dbo."Users"
                    ("FullName", "FirstName", "LastName", "MobileNumber", "Email",
                     "PasswordHash", "IsActive", "CreatedAt", "UpdatedAt", "FirebaseUid")
                VALUES
                    (@FullName, @FirstName, @LastName, @MobileNumber, @Email,
                     NULL, TRUE, NOW() AT TIME ZONE 'UTC', NULL, @FirebaseUid)
                RETURNING "UserId";
                """,
                connection,
                transaction))
            {
                insertUser.Parameters.Add("@FullName", NpgsqlDbType.Varchar, 200).Value = fullName;
                insertUser.Parameters.Add("@FirstName", NpgsqlDbType.Varchar, 100).Value = firstName;
                insertUser.Parameters.Add("@LastName", NpgsqlDbType.Varchar, 100).Value =
                    string.IsNullOrWhiteSpace(lastName) ? DBNull.Value : lastName;
                insertUser.Parameters.Add("@MobileNumber", NpgsqlDbType.Varchar, 20).Value = mobile;
                insertUser.Parameters.Add("@Email", NpgsqlDbType.Varchar, 320).Value =
                    string.IsNullOrWhiteSpace(request.Email)
                        ? DBNull.Value
                        : request.Email.Trim();
                insertUser.Parameters.Add("@FirebaseUid", NpgsqlDbType.Varchar, 128).Value = firebaseUid;

                var result = await insertUser.ExecuteScalarAsync(cancellationToken);

                if (result is null || result is DBNull)
                {
                    throw new InvalidOperationException("PostgreSQL did not return UserId.");
                }

                userId = Convert.ToInt32(result);
            }

            int addressId;

            await using (var insertAddress = new NpgsqlCommand(
                """
                INSERT INTO dbo."UserAddresses"
                    ("UserId", "FullAddress", "Landmark", "Area", "City", "Pincode",
                 "SocietyName", "WingName", "FlatNo", "IsDefault", "IsActive", "CreatedAt",
                 "Latitude", "Longitude", "AddressType", "UpdatedAt")
                VALUES
                    (@UserId, @FullAddress, @Landmark, @Area, 'Pune', @Pincode,
                 @SocietyName, @WingName, @FlatNo, TRUE, TRUE, NOW() AT TIME ZONE 'UTC',
                 @Latitude, @Longitude, @AddressType, NOW())
                RETURNING "AddressId";
                """,
                connection,
                transaction))
            {
                insertAddress.Parameters.Add("@UserId", NpgsqlDbType.Integer).Value = userId;
                insertAddress.Parameters.Add("@FullAddress", NpgsqlDbType.Varchar, 500).Value = fullAddress;
                insertAddress.Parameters.Add("@Landmark", NpgsqlDbType.Varchar, 200).Value =
                    request.NearestLocation?.Trim() ?? "";
                insertAddress.Parameters.Add("@Area", NpgsqlDbType.Varchar, 100).Value = area;
                insertAddress.Parameters.Add("@Pincode", NpgsqlDbType.Varchar, 10).Value =
                    string.IsNullOrWhiteSpace(request.Pincode) ? DBNull.Value : request.Pincode.Trim();
                insertAddress.Parameters.Add("@SocietyName", NpgsqlDbType.Varchar, 200).Value = society;
                insertAddress.Parameters.Add("@WingName", NpgsqlDbType.Varchar, 50).Value = wing ?? "";
                insertAddress.Parameters.Add("@FlatNo", NpgsqlDbType.Varchar, 30).Value = flat ?? "";
                insertAddress.Parameters.Add("@Latitude", NpgsqlDbType.Numeric).Value =
                    request.Latitude.HasValue ? request.Latitude.Value : DBNull.Value;
                insertAddress.Parameters.Add("@Longitude", NpgsqlDbType.Numeric).Value =
                    request.Longitude.HasValue ? request.Longitude.Value : DBNull.Value;
                insertAddress.Parameters.Add("@AddressType", NpgsqlDbType.Varchar, 20).Value =
                    string.IsNullOrWhiteSpace(request.AddressType)
                        ? DBNull.Value
                        : request.AddressType.Trim();

                var result = await insertAddress.ExecuteScalarAsync(cancellationToken);

                if (result is null || result is DBNull)
                {
                    throw new InvalidOperationException("PostgreSQL did not return AddressId.");
                }

                addressId = Convert.ToInt32(result);
            }

            await transaction.CommitAsync(cancellationToken);

            return StatusCode(
                StatusCodes.Status201Created,
                new SaveUserProfileResponse(userId, addressId));
        }
        catch (PostgresException exception)
        {
            _logger.LogError(exception, "Failed to save the user profile.");

            return Problem(
                title: "Could not save user details.",
                detail: "Check the API logs and database schema.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    [HttpPut("me")]
    public async Task<IActionResult> UpdateCurrentUser(
        SaveUserProfileRequest request,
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

        var firstName = request.FirstName.Trim();
        var lastName = request.LastName?.Trim();
        var mobile = request.MobileNumber.Trim();
        var area = request.Area.Trim();
        var society = request.SocietyName.Trim();
        var wing = request.WingName?.Trim();
        var flat = request.FlatNo?.Trim();
        var fullName = string.IsNullOrWhiteSpace(lastName)
            ? firstName
            : $"{firstName} {lastName}";

        var addressParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(flat))
        {
            addressParts.Add($"Flat {flat}");
        }
        if (!string.IsNullOrWhiteSpace(wing))
        {
            addressParts.Add($"Wing {wing}");
        }
        addressParts.Add(society);
        if (!string.IsNullOrWhiteSpace(request.Address))
        {
            addressParts.Add(request.Address.Trim());
        }
        var fullAddress = string.Join(", ", addressParts);

        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(
                IsolationLevel.Serializable,
                cancellationToken);

            int userId;
            await using (var findUser = new NpgsqlCommand(
                """
            SELECT "UserId"
            FROM dbo."Users"
            WHERE "FirebaseUid" = @FirebaseUid
              AND "IsActive" = TRUE
            FOR UPDATE;
            """,
                connection,
                transaction))
            {
                findUser.Parameters.Add("@FirebaseUid", NpgsqlDbType.Varchar, 128)
                    .Value = firebaseUid;
                var result = await findUser.ExecuteScalarAsync(cancellationToken);
                if (result is null || result is DBNull)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return NotFound(new { error = "User profile was not found." });
                }
                userId = Convert.ToInt32(result);
            }

            await using (var checkMobile = new NpgsqlCommand(
                """
            SELECT EXISTS (
                SELECT 1
                FROM dbo."Users"
                WHERE "MobileNumber" = @MobileNumber
                  AND "FirebaseUid" IS DISTINCT FROM @FirebaseUid
                  AND "IsActive" = TRUE
            );
            """,
                connection,
                transaction))
            {
                checkMobile.Parameters.Add("@MobileNumber", NpgsqlDbType.Varchar, 20)
                    .Value = mobile;
                checkMobile.Parameters.Add("@FirebaseUid", NpgsqlDbType.Varchar, 128)
                    .Value = firebaseUid;

                if (Equals(
                    await checkMobile.ExecuteScalarAsync(cancellationToken),
                    true))
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return Conflict(new
                    {
                        error = "An account already exists for this mobile number."
                    });
                }
            }

            await using (var updateUser = new NpgsqlCommand(
                """
            UPDATE dbo."Users"
            SET "FullName" = @FullName,
                "FirstName" = @FirstName,
                "LastName" = @LastName,
                "MobileNumber" = @MobileNumber,
                "Email" = @Email,
                "UpdatedAt" = NOW() AT TIME ZONE 'UTC'
            WHERE "UserId" = @UserId;
            """,
                connection,
                transaction))
            {
                updateUser.Parameters.Add("@FullName", NpgsqlDbType.Varchar, 200)
                    .Value = fullName;
                updateUser.Parameters.Add("@FirstName", NpgsqlDbType.Varchar, 100)
                    .Value = firstName;
                updateUser.Parameters.Add("@LastName", NpgsqlDbType.Varchar, 100)
                    .Value = string.IsNullOrWhiteSpace(lastName)
                        ? DBNull.Value
                        : lastName;
                updateUser.Parameters.Add("@MobileNumber", NpgsqlDbType.Varchar, 20)
                    .Value = mobile;
                updateUser.Parameters.Add("@Email", NpgsqlDbType.Varchar, 320)
                    .Value = string.IsNullOrWhiteSpace(request.Email)
                        ? DBNull.Value
                        : request.Email.Trim();
                updateUser.Parameters.Add("@UserId", NpgsqlDbType.Integer)
                    .Value = userId;
                await updateUser.ExecuteNonQueryAsync(cancellationToken);
            }

            int? addressId = null;
            await using (var findAddress = new NpgsqlCommand(
                """
            SELECT "AddressId"
            FROM dbo."UserAddresses"
            WHERE "UserId" = @UserId
              AND "IsActive" = TRUE
            ORDER BY "IsDefault" DESC, "AddressId" DESC
            LIMIT 1
            FOR UPDATE;
            """,
                connection,
                transaction))
            {
                findAddress.Parameters.Add("@UserId", NpgsqlDbType.Integer)
                    .Value = userId;
                var result = await findAddress.ExecuteScalarAsync(cancellationToken);
                if (result is not null && result is not DBNull)
                {
                    addressId = Convert.ToInt32(result);
                }
            }

            await using (var clearDefault = new NpgsqlCommand(
                """
            UPDATE dbo."UserAddresses"
            SET "IsDefault" = FALSE
            WHERE "UserId" = @UserId
              AND "IsActive" = TRUE;
            """,
                connection,
                transaction))
            {
                clearDefault.Parameters.Add("@UserId", NpgsqlDbType.Integer)
                    .Value = userId;
                await clearDefault.ExecuteNonQueryAsync(cancellationToken);
            }

            if (addressId.HasValue)
            {
                await using var updateAddress = new NpgsqlCommand(
                    """
                UPDATE dbo."UserAddresses"
                SET "FullAddress" = @FullAddress,
                    "Landmark" = @Landmark,
                    "Area" = @Area,
                    "City" = 'Pune',
                    "Pincode" = @Pincode,
                    "SocietyName" = @SocietyName,
                    "WingName" = @WingName,
                    "FlatNo" = @FlatNo,
                    "IsDefault" = TRUE,
                    "Latitude" = @Latitude,
                    "Longitude" = @Longitude,
                    "AddressType" = COALESCE(@AddressType, "AddressType"),
                    "UpdatedAt" = NOW() AT TIME ZONE 'UTC'
                WHERE "AddressId" = @AddressId
                  AND "UserId" = @UserId;
                """,
                    connection,
                    transaction);
                AddAddressParameters(
                    updateAddress,
                    request,
                    fullAddress,
                    userId);
                updateAddress.Parameters.Add("@AddressId", NpgsqlDbType.Integer)
                    .Value = addressId.Value;
                await updateAddress.ExecuteNonQueryAsync(cancellationToken);
            }
            else
            {
                await using var insertAddress = new NpgsqlCommand(
                    """
                INSERT INTO dbo."UserAddresses"
                    ("UserId", "FullAddress", "Landmark", "Area", "City",
                     "Pincode", "SocietyName", "WingName", "FlatNo",
                     "IsDefault", "IsActive", "CreatedAt", "Latitude",
                     "Longitude", "AddressType", "UpdatedAt")
                VALUES
                    (@UserId, @FullAddress, @Landmark, @Area, 'Pune',
                     @Pincode, @SocietyName, @WingName, @FlatNo,
                     TRUE, TRUE, NOW() AT TIME ZONE 'UTC', @Latitude,
                     @Longitude, @AddressType, NOW() AT TIME ZONE 'UTC')
                RETURNING "AddressId";
                """,
                    connection,
                    transaction);
                AddAddressParameters(
                    insertAddress,
                    request,
                    fullAddress,
                    userId);
                var result = await insertAddress.ExecuteScalarAsync(cancellationToken);
                if (result is null || result is DBNull)
                {
                    throw new InvalidOperationException(
                        "PostgreSQL did not return AddressId.");
                }
                addressId = Convert.ToInt32(result);
            }

            await transaction.CommitAsync(cancellationToken);
            return Ok(new SaveUserProfileResponse(userId, addressId!.Value));
        }
        catch (PostgresException exception)
        {
            _logger.LogError(exception, "Failed to update the user profile.");
            return Problem(
                title: "Could not update user details.",
                detail: "Check the API logs and database schema.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }



    //[HttpGet("by-mobile/{mobileNumber}")]
    //public async Task<IActionResult> GetByMobileNumber(
    //    string mobileNumber,
    //    CancellationToken cancellationToken)
    //{
    //    var firebaseUid = FirebaseUid;
    //    if (string.IsNullOrWhiteSpace(firebaseUid))
    //    {
    //        return Unauthorized();
    //    }

    //    if (string.IsNullOrWhiteSpace(mobileNumber))
    //    {
    //        return BadRequest(new { error = "Mobile number is required." });
    //    }

    //    var connectionString = _configuration.GetConnectionString("Default");

    //    if (string.IsNullOrWhiteSpace(connectionString))
    //    {
    //        return Problem(
    //            title: "Database is not configured.",
    //            statusCode: StatusCodes.Status503ServiceUnavailable);
    //    }

    //    const string sql =
    //        """
    //        SELECT
    //            u."UserId",
    //            u."FirstName",
    //            u."LastName",
    //            u."MobileNumber",
    //            a."FullAddress" AS "Address",
    //            a."Landmark" AS "NearestLocation",
    //            a."Area",
    //            a."Pincode",
    //            a."SocietyName",
    //            a."WingName",
    //            a."FlatNo",
    //            a."Latitude",
    //            a."Longitude",
    //            a."AddressType"
    //        FROM dbo."Users" AS u
    //        LEFT JOIN dbo."UserAddresses" AS a
    //            ON a."UserId" = u."UserId"
    //            AND a."IsActive" = TRUE
    //        WHERE u."MobileNumber" = @MobileNumber
    //          AND u."FirebaseUid" = @FirebaseUid
    //          AND u."IsActive" = TRUE
    //        ORDER BY a."IsDefault" DESC, a."AddressId" ASC
    //        LIMIT 1;
    //        """;

    //    try
    //    {
    //        await using var connection = new NpgsqlConnection(connectionString);
    //        await connection.OpenAsync(cancellationToken);

    //        await using var command = new NpgsqlCommand(sql, connection);
    //        command.Parameters.Add("@MobileNumber", NpgsqlDbType.Varchar, 20).Value = mobileNumber.Trim();
    //        command.Parameters.Add("@FirebaseUid", NpgsqlDbType.Varchar, 128).Value = firebaseUid;

    //        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

    //        if (!await reader.ReadAsync(cancellationToken))
    //        {
    //            return NotFound(new { error = "User not found." });
    //        }

    //        return Ok(new
    //        {
    //            UserId = reader.GetInt32(reader.GetOrdinal("UserId")),
    //            FirstName = reader.IsDBNull(reader.GetOrdinal("FirstName")) ? null : reader.GetString(reader.GetOrdinal("FirstName")),
    //            LastName = reader.IsDBNull(reader.GetOrdinal("LastName")) ? null : reader.GetString(reader.GetOrdinal("LastName")),
    //            MobileNumber = reader.GetString(reader.GetOrdinal("MobileNumber")),
    //            Address = reader.IsDBNull(reader.GetOrdinal("Address")) ? null : reader.GetString(reader.GetOrdinal("Address")),
    //            NearestLocation = reader.IsDBNull(reader.GetOrdinal("NearestLocation")) ? null : reader.GetString(reader.GetOrdinal("NearestLocation")),
    //            Area = reader.IsDBNull(reader.GetOrdinal("Area")) ? null : reader.GetString(reader.GetOrdinal("Area")),
    //            Pincode = reader.IsDBNull(reader.GetOrdinal("Pincode")) ? null : reader.GetString(reader.GetOrdinal("Pincode")),
    //            SocietyName = reader.IsDBNull(reader.GetOrdinal("SocietyName")) ? null : reader.GetString(reader.GetOrdinal("SocietyName")),
    //            WingName = reader.IsDBNull(reader.GetOrdinal("WingName")) ? null : reader.GetString(reader.GetOrdinal("WingName")),
    //            FlatNo = reader.IsDBNull(reader.GetOrdinal("FlatNo")) ? null : reader.GetString(reader.GetOrdinal("FlatNo")),
    //            Latitude = reader.IsDBNull(reader.GetOrdinal("Latitude")) ? (decimal?)null : reader.GetDecimal(reader.GetOrdinal("Latitude")),
    //            Longitude = reader.IsDBNull(reader.GetOrdinal("Longitude")) ? (decimal?)null : reader.GetDecimal(reader.GetOrdinal("Longitude")),
    //            AddressType = reader.IsDBNull(reader.GetOrdinal("AddressType")) ? null : reader.GetString(reader.GetOrdinal("AddressType"))
    //        });
    //    }
    //    catch (PostgresException exception)
    //    {
    //        _logger.LogError(exception, "Failed to fetch user by mobile number.");
    //        return Problem(
    //        title: "Could not retrieve user profile.",
    //        statusCode: StatusCodes.Status500InternalServerError);
    //    }
    //}

    [HttpGet("me")]
    public async Task<IActionResult> GetCurrentUser(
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

        const string sql =
            """
        SELECT
            u."UserId",
            u."FirstName",
            u."LastName",
            u."MobileNumber",
            a."FullAddress" AS "Address",
            a."Landmark" AS "NearestLocation",
            a."Area",
            a."Pincode",
            a."SocietyName",
            a."WingName",
            a."FlatNo",
            a."Latitude",
            a."Longitude",
            a."AddressType"
        FROM dbo."Users" AS u
        LEFT JOIN dbo."UserAddresses" AS a
            ON a."UserId" = u."UserId"
            AND a."IsActive" = TRUE
              WHERE u."FirebaseUid" = @FirebaseUid
        AND u."IsActive" = TRUE
        ORDER BY a."IsDefault" DESC, a."AddressId" ASC
        LIMIT 1;
        """;

        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);

            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.Add("@FirebaseUid", NpgsqlDbType.Varchar, 128)
                .Value = firebaseUid;

            await using var reader =
                await command.ExecuteReaderAsync(cancellationToken);

            if (!await reader.ReadAsync(cancellationToken))
            {
                return NotFound(new { error = "User not found." });
            }

            return Ok(new
            {
                UserId = reader.GetInt32(reader.GetOrdinal("UserId")),
                FirstName = reader.IsDBNull(reader.GetOrdinal("FirstName"))
                    ? null
                    : reader.GetString(reader.GetOrdinal("FirstName")),
                LastName = reader.IsDBNull(reader.GetOrdinal("LastName"))
                    ? null
                    : reader.GetString(reader.GetOrdinal("LastName")),
                MobileNumber = reader.GetString(reader.GetOrdinal("MobileNumber")),
                Address = reader.IsDBNull(reader.GetOrdinal("Address"))
                    ? null
                    : reader.GetString(reader.GetOrdinal("Address")),
                NearestLocation = reader.IsDBNull(reader.GetOrdinal("NearestLocation"))
                    ? null
                    : reader.GetString(reader.GetOrdinal("NearestLocation")),
                Area = reader.IsDBNull(reader.GetOrdinal("Area"))
                    ? null
                    : reader.GetString(reader.GetOrdinal("Area")),
                Pincode = reader.IsDBNull(reader.GetOrdinal("Pincode"))
                    ? null
                    : reader.GetString(reader.GetOrdinal("Pincode")),
                SocietyName = reader.IsDBNull(reader.GetOrdinal("SocietyName"))
                    ? null
                    : reader.GetString(reader.GetOrdinal("SocietyName")),
                WingName = reader.IsDBNull(reader.GetOrdinal("WingName"))
                    ? null
                    : reader.GetString(reader.GetOrdinal("WingName")),
                FlatNo = reader.IsDBNull(reader.GetOrdinal("FlatNo"))
                    ? null
                    : reader.GetString(reader.GetOrdinal("FlatNo")),
                Latitude = reader.IsDBNull(reader.GetOrdinal("Latitude"))
                    ? (decimal?)null
                    : reader.GetDecimal(reader.GetOrdinal("Latitude")),
                Longitude = reader.IsDBNull(reader.GetOrdinal("Longitude"))
                    ? (decimal?)null
                    : reader.GetDecimal(reader.GetOrdinal("Longitude")),
                AddressType = reader.IsDBNull(reader.GetOrdinal("AddressType"))
                    ? null
                    : reader.GetString(reader.GetOrdinal("AddressType"))
            });
        }
        catch (PostgresException exception)
        {
            _logger.LogError(exception, "Failed to fetch the current user profile.");

            return Problem(
                title: "Could not retrieve user profile.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    [HttpPost("addresses")]
    public async Task<IActionResult> SaveDeliveryAddress(
        SaveDeliveryAddressRequest request,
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

            int userId;
            await using (var findUser = new NpgsqlCommand(
                """
                SELECT "UserId"
                FROM dbo."Users"
                WHERE "FirebaseUid" = @FirebaseUid
                  AND "IsActive" = TRUE
                FOR UPDATE;
                """,
                connection,
                transaction))
            {
                findUser.Parameters.Add("@FirebaseUid", NpgsqlDbType.Varchar, 128).Value = firebaseUid;
                var result = await findUser.ExecuteScalarAsync(cancellationToken);
                if (result is null || result is DBNull)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return NotFound(new { error = "Complete your user profile before saving an address." });
                }

                userId = Convert.ToInt32(result);
            }

            await using (var clearDefault = new NpgsqlCommand(
                """
                UPDATE dbo."UserAddresses"
                SET "IsDefault" = FALSE
                WHERE "UserId" = @UserId
                  AND "IsActive" = TRUE;
                """,
                connection,
                transaction))
            {
                clearDefault.Parameters.Add("@UserId", NpgsqlDbType.Integer).Value = userId;
                await clearDefault.ExecuteNonQueryAsync(cancellationToken);
            }

            int addressId;
            await using (var insertAddress = new NpgsqlCommand(
                """
                INSERT INTO dbo."UserAddresses"
                    ("UserId", "FullAddress", "Landmark", "Area", "City", "Pincode",
                     "SocietyName", "WingName", "FlatNo", "IsDefault", "IsActive",
                     "CreatedAt", "Latitude", "Longitude", "AddressType", "UpdatedAt")
                VALUES
                    (@UserId, @FullAddress, @Landmark, @Area, @City, @Pincode,
                     @SocietyName, @WingName, @FlatNo, TRUE, TRUE, NOW() AT TIME ZONE 'UTC',
                     @Latitude, @Longitude, @AddressType, NOW())
                RETURNING "AddressId";
                """,
                connection,
                transaction))
            {
                insertAddress.Parameters.Add("@UserId", NpgsqlDbType.Integer).Value = userId;
                insertAddress.Parameters.Add("@FullAddress", NpgsqlDbType.Varchar, 500).Value = request.FullAddress.Trim();
                insertAddress.Parameters.Add("@Landmark", NpgsqlDbType.Varchar, 200).Value = request.Landmark?.Trim() ?? "";
                insertAddress.Parameters.Add("@Area", NpgsqlDbType.Varchar, 100).Value = request.Area.Trim();
                insertAddress.Parameters.Add("@City", NpgsqlDbType.Varchar, 100).Value =
                    string.IsNullOrWhiteSpace(request.City) ? "Pune" : request.City.Trim();
                insertAddress.Parameters.Add("@Pincode", NpgsqlDbType.Varchar, 10).Value =
                    string.IsNullOrWhiteSpace(request.Pincode) ? DBNull.Value : request.Pincode.Trim();
                insertAddress.Parameters.Add("@SocietyName", NpgsqlDbType.Varchar, 200).Value = request.SocietyName?.Trim() ?? "";
                insertAddress.Parameters.Add("@WingName", NpgsqlDbType.Varchar, 50).Value = request.WingName?.Trim() ?? "";
                insertAddress.Parameters.Add("@FlatNo", NpgsqlDbType.Varchar, 30).Value = request.FlatNo?.Trim() ?? "";
                insertAddress.Parameters.Add("@Latitude", NpgsqlDbType.Numeric).Value =
                    request.Latitude.HasValue ? request.Latitude.Value : DBNull.Value;
                insertAddress.Parameters.Add("@Longitude", NpgsqlDbType.Numeric).Value =
                    request.Longitude.HasValue ? request.Longitude.Value : DBNull.Value;
                insertAddress.Parameters.Add("@AddressType", NpgsqlDbType.Varchar, 20).Value =
                    string.IsNullOrWhiteSpace(request.AddressType) ? DBNull.Value : request.AddressType.Trim();

                var result = await insertAddress.ExecuteScalarAsync(cancellationToken);
                if (result is null || result is DBNull)
                {
                    throw new InvalidOperationException("PostgreSQL did not return AddressId.");
                }

                addressId = Convert.ToInt32(result);
            }

            await transaction.CommitAsync(cancellationToken);
            return StatusCode(
                StatusCodes.Status201Created,
                new SaveDeliveryAddressResponse(addressId));
        }
        catch (PostgresException exception)
        {
            _logger.LogError(exception, "Failed to save a delivery address.");
            return Problem(
                title: "Could not save the delivery address.",
                detail: "Check the API logs and database schema.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    [HttpGet("addresses")]
    public async Task<IActionResult> GetDeliveryAddresses(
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

        const string sql =
            """
            SELECT a."AddressId", a."FullAddress", a."Landmark", a."Area",
                   a."City", a."Pincode", a."SocietyName", a."WingName",
                   a."FlatNo", a."IsDefault", a."Latitude", a."Longitude",
                   a."AddressType"
            FROM dbo."UserAddresses" AS a
            INNER JOIN dbo."Users" AS u ON u."UserId" = a."UserId"
            WHERE u."FirebaseUid" = @FirebaseUid
              AND u."IsActive" = TRUE
              AND a."IsActive" = TRUE
            ORDER BY a."IsDefault" DESC, a."AddressId" DESC;
            """;

        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.Add("@FirebaseUid", NpgsqlDbType.Varchar, 128).Value = firebaseUid;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);

            var addresses = new List<object>();
            while (await reader.ReadAsync(cancellationToken))
            {
                addresses.Add(new
                {
                    AddressId = reader.GetInt32(reader.GetOrdinal("AddressId")),
                    FullAddress = reader.GetString(reader.GetOrdinal("FullAddress")),
                    Landmark = reader.IsDBNull(reader.GetOrdinal("Landmark")) ? null : reader.GetString(reader.GetOrdinal("Landmark")),
                    Area = reader.GetString(reader.GetOrdinal("Area")),
                    City = reader.IsDBNull(reader.GetOrdinal("City")) ? null : reader.GetString(reader.GetOrdinal("City")),
                    Pincode = reader.IsDBNull(reader.GetOrdinal("Pincode")) ? null : reader.GetString(reader.GetOrdinal("Pincode")),
                    SocietyName = reader.IsDBNull(reader.GetOrdinal("SocietyName")) ? null : reader.GetString(reader.GetOrdinal("SocietyName")),
                    WingName = reader.IsDBNull(reader.GetOrdinal("WingName")) ? null : reader.GetString(reader.GetOrdinal("WingName")),
                    FlatNo = reader.IsDBNull(reader.GetOrdinal("FlatNo")) ? null : reader.GetString(reader.GetOrdinal("FlatNo")),
                    IsDefault = reader.GetBoolean(reader.GetOrdinal("IsDefault")),
                    Latitude = reader.IsDBNull(reader.GetOrdinal("Latitude")) ? (decimal?)null : reader.GetDecimal(reader.GetOrdinal("Latitude")),
                    Longitude = reader.IsDBNull(reader.GetOrdinal("Longitude")) ? (decimal?)null : reader.GetDecimal(reader.GetOrdinal("Longitude")),
                    AddressType = reader.IsDBNull(reader.GetOrdinal("AddressType")) ? null : reader.GetString(reader.GetOrdinal("AddressType"))
                });
            }

            return Ok(addresses);
        }
        catch (PostgresException exception)
        {
            _logger.LogError(exception, "Failed to fetch delivery addresses.");
            return Problem(
                title: "Could not retrieve delivery addresses.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static void AddAddressParameters(
        NpgsqlCommand command,
        SaveUserProfileRequest request,
        string fullAddress,
        int userId)
    {
        command.Parameters.Add("@UserId", NpgsqlDbType.Integer).Value = userId;
        command.Parameters.Add("@FullAddress", NpgsqlDbType.Varchar, 500)
            .Value = fullAddress;
        command.Parameters.Add("@Landmark", NpgsqlDbType.Varchar, 200)
            .Value = request.NearestLocation?.Trim() ?? "";
        command.Parameters.Add("@Area", NpgsqlDbType.Varchar, 100)
            .Value = request.Area.Trim();
        command.Parameters.Add("@Pincode", NpgsqlDbType.Varchar, 10)
            .Value = string.IsNullOrWhiteSpace(request.Pincode)
                ? DBNull.Value
                : request.Pincode.Trim();
        command.Parameters.Add("@SocietyName", NpgsqlDbType.Varchar, 200)
            .Value = request.SocietyName.Trim();
        command.Parameters.Add("@WingName", NpgsqlDbType.Varchar, 50)
            .Value = request.WingName?.Trim() ?? "";
        command.Parameters.Add("@FlatNo", NpgsqlDbType.Varchar, 30)
            .Value = request.FlatNo?.Trim() ?? "";
        command.Parameters.Add("@Latitude", NpgsqlDbType.Numeric)
            .Value = request.Latitude.HasValue
                ? request.Latitude.Value
                : DBNull.Value;
        command.Parameters.Add("@Longitude", NpgsqlDbType.Numeric)
            .Value = request.Longitude.HasValue
                ? request.Longitude.Value
                : DBNull.Value;
        command.Parameters.Add("@AddressType", NpgsqlDbType.Varchar, 20)
            .Value = string.IsNullOrWhiteSpace(request.AddressType)
                ? DBNull.Value
                : request.AddressType.Trim();
    }

    private string? FirebaseUid =>
        User.FindFirst("user_id")?.Value ??
        User.FindFirst("sub")?.Value ??
        User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
}
