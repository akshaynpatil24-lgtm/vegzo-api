using System.ComponentModel.DataAnnotations;

namespace MyApp.Api.Models;

public sealed class CreateOrderRequest
{
    [Required]
    [StringLength(64, MinimumLength = 16)]
    public string IdempotencyKey { get; set; } = string.Empty;

    [Required]
    [MinLength(1)]
    [MaxLength(100)]
    public List<CreateOrderItemRequest> Items { get; set; } = [];

    public string? CouponCode { get; set; }
}

public sealed class CreateOrderItemRequest
{
    [Range(1, long.MaxValue)]
    public long ProductId { get; set; }

    [Range(1, long.MaxValue)]
    public long? VariantId { get; set; }

    [Range(1, 100)]
    public int Quantity { get; set; }
}
