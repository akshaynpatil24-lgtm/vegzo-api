using System.ComponentModel.DataAnnotations;

//namespace YourApi.Models;

namespace MyApp.Api.Models;

public sealed class SaveUserProfileRequest
{
    [Required, StringLength(100)]
    public string FirstName { get; set; } = "";

    [StringLength(100)]
    public string? LastName { get; set; }

    [Required, RegularExpression(@"^\d{10}$")]
    public string MobileNumber { get; set; } = "";

    [StringLength(300)]
    public string? Address { get; set; }

    [Required, RegularExpression(@"^(?i:Pimple-Saudagar|Wakad|Rahatni|Kalewadi)$")]
    public string Area { get; set; } = "";

    [Required, StringLength(200)]
    public string SocietyName { get; set; } = "";

    [Required, StringLength(50)]
    public string WingName { get; set; } = "";

    [Required, StringLength(30)]
    public string FlatNo { get; set; } = "";

    [RegularExpression(@"^\d{6}$")]
    public string? Pincode { get; set; }

    [StringLength(200)]
    public string? NearestLocation { get; set; }
}

public sealed record SaveUserProfileResponse(int UserId, int AddressId);