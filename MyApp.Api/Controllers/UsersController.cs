

using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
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
                title: "SQL Server is not configured.",
                detail: "Configure the VegzoDb connection string.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var firstName = request.FirstName.Trim();
        var lastName = request.LastName?.Trim();
        var mobile = request.MobileNumber.Trim();
        var area = request.Area.Trim();
        var society = request.SocietyName.Trim();
        var wing = request.WingName.Trim();
        var flat = request.FlatNo.Trim();

        var fullName = string.IsNullOrWhiteSpace(lastName)
            ? firstName
            : $"{firstName} {lastName}";

        var fullAddress = $"Flat {flat}, Wing {wing}, {society}";
        if (!string.IsNullOrWhiteSpace(request.Address))
        {
            fullAddress += $", {request.Address.Trim()}";
        }

        try
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);

            await using var transaction =
                (SqlTransaction)await connection.BeginTransactionAsync(
                    IsolationLevel.Serializable,
                    cancellationToken);

            await using (var checkUser = new SqlCommand(""" SELECT [UserId] FROM [dbo].[Users] WITH (UPDLOCK, HOLDLOCK) WHERE [MobileNumber] = @MobileNumber; """, connection, transaction))
            {
                checkUser.Parameters.Add("@MobileNumber", SqlDbType.NVarChar, 20).Value = mobile;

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

            await using (var insertUser = new SqlCommand(
                """
                INSERT INTO [dbo].[Users]
                    ([FullName], [FirstName], [LastName], [MobileNumber], [Email],
                     [PasswordHash], [IsActive], [CreatedAt], [UpdatedAt])
                OUTPUT INSERTED.[UserId]
                VALUES
                    (@FullName, @FirstName, @LastName, @MobileNumber, NULL,
                     NULL, 1, SYSUTCDATETIME(), NULL);
                """,
                connection,
                transaction))
            {
                insertUser.Parameters
                    .Add("@FullName", SqlDbType.NVarChar, 200).Value = fullName;
                insertUser.Parameters
                    .Add("@FirstName", SqlDbType.NVarChar, 100).Value = firstName;
                insertUser.Parameters
                    .Add("@LastName", SqlDbType.NVarChar, 100).Value =
                        string.IsNullOrWhiteSpace(lastName)
                            ? DBNull.Value
                            : lastName;
                insertUser.Parameters
                    .Add("@MobileNumber", SqlDbType.NVarChar, 20).Value = mobile;

                Console.WriteLine();
                var result = await insertUser.ExecuteScalarAsync(cancellationToken);

                if (result is null || result is DBNull)
                {
                    throw new InvalidOperationException(
                        "SQL Server did not return UserId.");
                }

                userId = Convert.ToInt32(result);
            }

            int addressId;

            await using (var insertAddress = new SqlCommand(
                """
                INSERT INTO [dbo].[UserAddresses]
                    ([UserId], [FullAddress], [Landmark], [Area], [City], [Pincode],
                     [SocietyName], [WingName], [FlatNo], [IsDefault], [IsActive], [CreatedAt])
                OUTPUT INSERTED.[AddressId]
                VALUES
                    (@UserId, @FullAddress, @Landmark, @Area, N'Pune', @Pincode,
                     @SocietyName, @WingName, @FlatNo, 1, 1, SYSUTCDATETIME());
                """,
                connection,
                transaction))
            {
                insertAddress.Parameters
                    .Add("@UserId", SqlDbType.Int).Value = userId;
                insertAddress.Parameters
                    .Add("@FullAddress", SqlDbType.NVarChar, 500)
                    .Value = fullAddress;
                insertAddress.Parameters
                    .Add("@Landmark", SqlDbType.NVarChar, 200)
                    .Value = request.NearestLocation?.Trim() ?? "";
                insertAddress.Parameters
                    .Add("@Area", SqlDbType.NVarChar, 100).Value = area;
                insertAddress.Parameters
                    .Add("@Pincode", SqlDbType.NVarChar, 10)
                    .Value = string.IsNullOrWhiteSpace(request.Pincode)
                        ? DBNull.Value
                        : request.Pincode.Trim();
                insertAddress.Parameters
                    .Add("@SocietyName", SqlDbType.NVarChar, 200).Value = society;
                insertAddress.Parameters
                    .Add("@WingName", SqlDbType.NVarChar, 50).Value = wing;
                insertAddress.Parameters
                    .Add("@FlatNo", SqlDbType.NVarChar, 30).Value = flat;

                Console.WriteLine();
                var result = await insertAddress.ExecuteScalarAsync(cancellationToken);

                if (result is null || result is DBNull)
                {
                    throw new InvalidOperationException(
                        "SQL Server did not return AddressId.");
                }

                addressId = Convert.ToInt32(result);
            }

            await transaction.CommitAsync(cancellationToken);

            return StatusCode(
                StatusCodes.Status201Created,
                new SaveUserProfileResponse(userId, addressId));
        }
        catch (SqlException exception)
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
                title: "SQL Server is not configured.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        const string sql = """ SELECT TOP (1)  u.UserId, u.FirstName,  u.LastName,  u.MobileNumber, a.FullAddress AS Address, a.Landmark AS NearestLocation, a.Area, a.Pincode, a.SocietyName, a.WingName, a.FlatNo FROM dbo.Users AS u   LEFT JOIN dbo.UserAddresses AS a   ON a.UserId = u.UserId  AND a.IsActive = 1  WHERE u.MobileNumber = @MobileNumber  ORDER BY  CASE WHEN a.IsDefault = 1 THEN 0 ELSE 1 END, a.CreatedAt DESC;  """;

        try
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);

            await using var command = new SqlCommand(sql, connection);
            command.Parameters
                .Add("@MobileNumber", SqlDbType.NVarChar, 20)
                .Value = mobileNumber.Trim();

            await using var reader =
                await command.ExecuteReaderAsync(cancellationToken);

            if (!await reader.ReadAsync(cancellationToken))
            {
                return NotFound();
            }

            string? ReadNullableString(string columnName)
            {
                var ordinal = reader.GetOrdinal(columnName);
                return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
            }

            return Ok(new
            {
               // userId = reader.GetInt32(reader.GetOrdinal("UserId")),
                userId = Convert.ToInt64(reader["UserId"]),
                firstName = ReadNullableString("FirstName"),
                lastName = ReadNullableString("LastName"),
                mobileNumber = ReadNullableString("MobileNumber"),
                address = ReadNullableString("Address"),
                nearestLocation = ReadNullableString("NearestLocation"),
                area = ReadNullableString("Area"),
                pincode = ReadNullableString("Pincode"),
                societyName = ReadNullableString("SocietyName"),
                wingName = ReadNullableString("WingName"),
                flatNo = ReadNullableString("FlatNo")
            });
        }
        catch (SqlException exception)
        {
            _logger.LogError(exception, "Failed to look up a user profile.");

            return Problem(
                title: "Could not look up the user profile.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }
}