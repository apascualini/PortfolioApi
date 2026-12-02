using System.ComponentModel.DataAnnotations.Schema;

namespace PortfolioApi.Models;

public class Product
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    [Column(TypeName = "decimal(18,2)")]
    public decimal Price { get; set; }

    public int Stock { get; set; }
    public string? ImageUrl { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public int CategoryId { get; set; }
    public Category? Category { get; set; }

    // Dimensiones para cotización logística (Zippin)
    public int WeightGrams { get; set; } = 500;   // Ej: 500g por defecto
    public int HeightCm { get; set; } = 10;
    public int WidthCm { get; set; } = 15;
    public int LengthCm { get; set; } = 20;

}