using Microsoft.EntityFrameworkCore;
using MyApp.Api.Models;

namespace YourProjectName.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
    {
    }

    public DbSet<Products> Products { get; set; }

    public DbSet<Category> Categories { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Map all tables to the "dbo" schema in PostgreSQL
        modelBuilder.HasDefaultSchema("dbo");

        modelBuilder.Entity<Products>().HasKey(p => p.ProductId);
        modelBuilder.Entity<Category>().HasKey(c => c.CategoryId);
    }
}
