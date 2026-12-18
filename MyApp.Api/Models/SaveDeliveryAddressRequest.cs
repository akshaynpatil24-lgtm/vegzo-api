using System.ComponentModel.DataAnnotations;

namespace MyApp.Api.Models;

public sealed class SaveDeliveryAddressRequest : IValidatableObject
{
    [Required, StringLength(500)]
    public string FullAddress { get; set; } = "";

    [StringLength(200)]
    public string? Landmark { get; set; }

    [Required, StringLength(100)]
    public string Area { get; set; } = "";

    [StringLength(100)]
    public string City { get; set; } = "Pune";

    [RegularExpression(@"^\d{6}$")]
    public string? Pincode { get; set; }

    [StringLength(200)]
    public string? SocietyName { get; set; }

    [StringLength(50)]
    public string? WingName { get; set; }

    [StringLength(30)]
    public string? FlatNo { get; set; }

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

public sealed record SaveDeliveryAddressResponse(int AddressId);
