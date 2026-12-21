using Microsoft.EntityFrameworkCore;
using MyApp.Api.Models;

namespace YourProjectName.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
    {
    }

    public DbSet<Products> Products { get; set; }

    public DbSet<ProductVariant> ProductVariants { get; set; }

    public DbSet<Category> Categories { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Map all tables to the "dbo" schema in PostgreSQL
        modelBuilder.HasDefaultSchema("dbo");

        modelBuilder.Entity<Products>().HasKey(p => p.ProductId);
        modelBuilder.Entity<Products>().Ignore(p => p.Price);
        modelBuilder.Entity<Products>()
            .HasMany(p => p.Variants)
            .WithOne()
            .HasForeignKey(variant => variant.ProductId);

        modelBuilder.Entity<ProductVariant>().HasKey(variant => variant.VariantId);
        modelBuilder.Entity<Category>().HasKey(c => c.CategoryId);
    }
}
