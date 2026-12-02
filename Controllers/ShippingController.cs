using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PortfolioApi.Data;
using PortfolioApi.DTOs;

namespace PortfolioApi.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ShippingController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<ShippingController> _logger;

    public ShippingController(
        AppDbContext context,
        IConfiguration config,
        IHttpClientFactory httpClientFactory,
        ILogger<ShippingController> logger)
    {
        _context = context;
        _config = config;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    // POST: api/shipping/quote
    [HttpPost("quote")]
    public async Task<ActionResult<IEnumerable<ShippingOptionDto>>> QuoteShipping(ShippingQuoteRequest request)
    {
        // Limpiar Código Postal (extraer solo los 4 dígitos numéricos para Zippin)
        var digitsOnly = new string(request.PostalCode.Where(char.IsDigit).ToArray());
        if (digitsOnly.Length != 4)
            return BadRequest(new { message = "Ingresá un Código Postal argentino válido de 4 dígitos." });

        var productIds = request.Items.Select(i => i.ProductId).Distinct().ToList();
        var products = await _context.Products
            .AsNoTracking()
            .Where(p => productIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id);

        decimal declaredValue = 0;
        var packages = new List<object>();

        foreach (var item in request.Items)
        {
            if (!products.TryGetValue(item.ProductId, out var prod)) continue;

            declaredValue += prod.Price * item.Quantity;

            // Armamos los bultos según el peso/medidas reales de cada producto
            for (int i = 0; i < item.Quantity; i++)
            {
                packages.Add(new
                {
                    weight = Math.Max(100, prod.WeightGrams),
                    height = Math.Max(1, prod.HeightCm),
                    width = Math.Max(1, prod.WidthCm),
                    length = Math.Max(1, prod.LengthCm),
                    classification_id = 1
                });
            }
        }

        var apiKey = _config["Zippin:ApiKey"];
        var apiSecret = _config["Zippin:ApiSecret"];
        var originId = _config["Zippin:OriginId"];

        // Si Zippin está configurado, cotizamos en tiempo real vía POST /v2/shipments/quote
        if (!string.IsNullOrEmpty(apiKey) && !string.IsNullOrEmpty(apiSecret) && !string.IsNullOrEmpty(originId))
        {
            try
            {
                var client = _httpClientFactory.CreateClient();
                var url = string.Concat("https://", "api.", "zipnova.com.ar", "/v2/shipments/quote");

                var authBytes = Encoding.UTF8.GetBytes($"{apiKey}:{apiSecret}");
                using var httpReq = new HttpRequestMessage(HttpMethod.Post, url);
                httpReq.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(authBytes));
                httpReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                var zippinPayload = new
                {
                    account_id = _config["Zippin:AccountId"],
                    origin_id = originId,
                    declared_value = declaredValue,
                    items = packages,
                    destination = new
                    {
                        zipcode = digitsOnly,
                        city = request.City.Trim(),
                        state = request.Province.Trim()
                    }
                };

                httpReq.Content = new StringContent(JsonSerializer.Serialize(zippinPayload), Encoding.UTF8, "application/json");
                var res = await client.SendAsync(httpReq);
                var json = await res.Content.ReadAsStringAsync();

                if (res.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(json);
                    var options = new List<ShippingOptionDto>();

                    if (doc.RootElement.TryGetProperty("results", out var resultsArr) &&
                        resultsArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var r in resultsArr.EnumerateArray())
                        {
                            var carrierName = r.TryGetProperty("carrier", out var cObj) && cObj.TryGetProperty("name", out var cName)
                                ? cName.GetString() ?? "Correo"
                                : "Correo";

                            var serviceType = r.TryGetProperty("service_type", out var st)
                                ? st.GetString() ?? "standard_delivery"
                                : "standard_delivery";

                            // Filtramos solo envío a domicilio estándar y expreso
                            if (serviceType is not ("standard_delivery" or "express_delivery"))
                                continue;

                            decimal price = 0;
                            if (r.TryGetProperty("amounts", out var am) && am.TryGetProperty("price_incl_tax", out var pVal))
                                price = pVal.GetDecimal();

                            int minDays = 2, maxDays = 5;
                            if (r.TryGetProperty("delivery_time", out var dt))
                            {
                                if (dt.TryGetProperty("min", out var dMin) && dMin.ValueKind == JsonValueKind.Number)
                                    minDays = dMin.GetInt32();
                                if (dt.TryGetProperty("max", out var dMax) && dMax.ValueKind == JsonValueKind.Number)
                                    maxDays = dMax.GetInt32();
                            }

                            var label = serviceType == "express_delivery"
                                ? $"{carrierName} Expreso ({minDays} a {maxDays} días hábiles)"
                                : $"{carrierName} Estándar ({minDays} a {maxDays} días hábiles)";

                            options.Add(new ShippingOptionDto(carrierName, serviceType, label, Math.Ceiling(price), minDays, maxDays));
                        }
                    }

                    if (options.Count > 0)
                        return Ok(options.OrderBy(o => o.Price));
                }
                else
                {
                    _logger.LogWarning("Zippin devolvió {StatusCode}: {Body}", res.StatusCode, json);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error cotizando envío con Zippin para CP {PostalCode}", digitsOnly);
            }
        }

        // Respaldo automático si Zippin no está configurado o no devuelve opciones para ese CP
        bool isCaba = digitsOnly.StartsWith("10") || digitsOnly.StartsWith("11") || digitsOnly.StartsWith("12") || digitsOnly.StartsWith("14");
        var fallback = new List<ShippingOptionDto>
        {
            new("Envío Estándar", "standard_delivery", "Envío a domicilio (3 a 5 días hábiles)", isCaba ? 4500 : 8500, 3, 5)
        };

        return Ok(fallback);
    }
}
