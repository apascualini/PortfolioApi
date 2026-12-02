using System.ComponentModel.DataAnnotations;

namespace PortfolioApi.DTOs;

public class ShippingQuoteRequest
{
    [Required, MaxLength(15)]
    public string PostalCode { get; set; } = string.Empty;

    [Required, MaxLength(100)]
    public string City { get; set; } = string.Empty;

    [Required, MaxLength(100)]
    public string Province { get; set; } = string.Empty;

    [Required, MinLength(1)]
    public List<CartItemRequest> Items { get; set; } = new();
}

public record ShippingOptionDto(
    string CarrierName,      // Ej: "Correo Argentino", "Andreani"
    string ServiceType,      // Ej: "standard_delivery", "pickup_point"
    string ServiceLabel,     // Ej: "Envío a domicilio (3 a 5 días hábiles)"
    decimal Price,
    int EstimatedDaysMin,
    int EstimatedDaysMax
);
