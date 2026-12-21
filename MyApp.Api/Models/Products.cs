namespace MyApp.Api.Models
{
    public class Products
    {
        public long ProductId { get; set; }

        public int CategoryId { get; set; }

        public string ProductName { get; set; } = string.Empty;

        public string? MarathiName { get; set; }

        public string? Description { get; set; }

        public string? ImageUrl { get; set; }

        public ICollection<ProductVariant> Variants { get; set; } = [];

        public decimal? Price => Variants
            .Where(variant => variant.IsAvailable)
            .OrderBy(variant => variant.DisplayOrder)
            .Select(variant => (decimal?)variant.Price)
            .FirstOrDefault();

        public bool IsAvailable { get; set; }

        public int DisplayOrder { get; set; }

        public DateTime CreatedAt { get; set; }

        public DateTime? UpdatedAt { get; set; }
    }
}
