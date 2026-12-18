using System.ComponentModel.DataAnnotations;

//namespace YourApi.Models;

namespace MyApp.Api.Models;

public sealed class SaveUserProfileRequest : IValidatableObject
{
    [Required, StringLength(100)]
    public string FirstName { get; set; } = "";

    [StringLength(100)]
    public string? LastName { get; set; }

    [Required, RegularExpression(@"^\d{10}$")]
    public string MobileNumber { get; set; } = "";

    [EmailAddress, StringLength(320)]
    public string? Email { get; set; }

    [StringLength(300)]
    public string? Address { get; set; }

    [Required, RegularExpression(@"^(?i:Pimple-Saudagar|Wakad|Rahatni|Kalewadi)$")]
    public string Area { get; set; } = "";

    [Required, StringLength(200)]
    public string SocietyName { get; set; } = "";

    [StringLength(50)]
    public string? WingName { get; set; }

    [StringLength(30)]
    public string? FlatNo { get; set; }

    [RegularExpression(@"^\d{6}$")]
    public string? Pincode { get; set; }

    [StringLength(200)]
    public string? NearestLocation { get; set; }

    [Range(typeof(decimal), "-90", "90")]
    public decimal? Latitude { get; set; }

    [Range(typeof(decimal), "-180", "180")]
    public decimal? Longitude { get; set; }

    [StringLength(20)]
    public string? AddressType { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Latitude.HasValue != Longitude.HasValue)
        {
            yield return new ValidationResult(
                "Latitude and longitude must be provided together.",
                [nameof(Latitude), nameof(Longitude)]);
        }
    }
}

public sealed record SaveUserProfileResponse(int UserId, int AddressId);