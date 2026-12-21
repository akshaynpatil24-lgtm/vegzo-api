namespace MyApp.Api.Models;

public sealed class ProductVariant
{
    public long VariantId { get; set; }

    public long ProductId { get; set; }

    public string VariantName { get; set; } = string.Empty;

    public decimal QuantityValue { get; set; }

    public string UnitType { get; set; } = string.Empty;

    public int WeightInGrams { get; set; }

    public decimal Price { get; set; }

    public bool IsAvailable { get; set; }

    public int DisplayOrder { get; set; }

    public DateTime? UpdatedAt { get; set; }
}
