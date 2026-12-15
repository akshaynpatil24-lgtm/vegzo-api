using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;
using System.Data;
using MyApp.Api.Models;

namespace YourApi.Controllers;

[ApiController]
[Route("api/[controller]")]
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
                FOR UPDATE;
                """,
                connection,
                transaction))
            {
                checkUser.Parameters.Add("@MobileNumber", NpgsqlDbType.Varchar, 20).Value = mobile;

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
                     "PasswordHash", "IsActive", "CreatedAt", "UpdatedAt")
                VALUES
                    (@FullName, @FirstName, @LastName, @MobileNumber, NULL,
                     NULL, TRUE, NOW() AT TIME ZONE 'UTC', NULL)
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
                     "SocietyName", "WingName", "FlatNo", "IsDefault", "IsActive", "CreatedAt")
                VALUES
                    (@UserId, @FullAddress, @Landmark, @Area, 'Pune', @Pincode,
                     @SocietyName, @WingName, @FlatNo, TRUE, TRUE, NOW() AT TIME ZONE 'UTC')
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

    [HttpGet("by-mobile/{mobileNumber}")]
    public async Task<IActionResult> GetByMobileNumber(
        string mobileNumber,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(mobileNumber))
        {
            return BadRequest(new { error = "Mobile number is required." });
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
                a."FlatNo"
            FROM dbo."Users" AS u
            LEFT JOIN dbo."UserAddresses" AS a
                ON a."UserId" = u."UserId"
                AND a."IsActive" = TRUE
            WHERE u."MobileNumber" = @MobileNumber
              AND u."IsActive" = TRUE
            ORDER BY a."IsDefault" DESC, a."AddressId" ASC
            LIMIT 1;
            """;

        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);

            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.Add("@MobileNumber", NpgsqlDbType.Varchar, 20).Value = mobileNumber.Trim();

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);

            if (!await reader.ReadAsync(cancellationToken))
            {
                return NotFound(new { error = "User not found." });
            }

            return Ok(new
            {
                UserId = reader.GetInt32(reader.GetOrdinal("UserId")),
                FirstName = reader.IsDBNull(reader.GetOrdinal("FirstName")) ? null : reader.GetString(reader.GetOrdinal("FirstName")),
                LastName = reader.IsDBNull(reader.GetOrdinal("LastName")) ? null : reader.GetString(reader.GetOrdinal("LastName")),
                MobileNumber = reader.GetString(reader.GetOrdinal("MobileNumber")),
                Address = reader.IsDBNull(reader.GetOrdinal("Address")) ? null : reader.GetString(reader.GetOrdinal("Address")),
                NearestLocation = reader.IsDBNull(reader.GetOrdinal("NearestLocation")) ? null : reader.GetString(reader.GetOrdinal("NearestLocation")),
                Area = reader.IsDBNull(reader.GetOrdinal("Area")) ? null : reader.GetString(reader.GetOrdinal("Area")),
                Pincode = reader.IsDBNull(reader.GetOrdinal("Pincode")) ? null : reader.GetString(reader.GetOrdinal("Pincode")),
                SocietyName = reader.IsDBNull(reader.GetOrdinal("SocietyName")) ? null : reader.GetString(reader.GetOrdinal("SocietyName")),
                WingName = reader.IsDBNull(reader.GetOrdinal("WingName")) ? null : reader.GetString(reader.GetOrdinal("WingName")),
                FlatNo = reader.IsDBNull(reader.GetOrdinal("FlatNo")) ? null : reader.GetString(reader.GetOrdinal("FlatNo"))
            });
        }
        catch (PostgresException exception)
        {
            _logger.LogError(exception, "Failed to fetch user by mobile number.");
            return Problem(
            title: "Could not retrieve user profile.",
            statusCode: StatusCodes.Status500InternalServerError);
        }
    }
}
