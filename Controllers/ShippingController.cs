using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PortfolioApi.Data;
using PortfolioApi.DTOs;
using PortfolioApi.Services;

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


    [HttpPost("webhook")]
    public async Task<IActionResult> ZipnovaWebhook([FromServices] EmailService emailService)
    {
        using var reader = new StreamReader(Request.Body);
        var rawBody = await reader.ReadToEndAsync();
        _logger.LogInformation("Zipnova Webhook recibido: {Body}", rawBody);

        if (string.IsNullOrWhiteSpace(rawBody))
            return Ok(new { received = true });

        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;

            // Zipnova suele enviar el objeto dentro de "data" o en la raíz
            var data = root.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Object
                ? dataProp
                : root;

            var shipmentId = data.TryGetProperty("id", out var idProp) ? idProp.ToString() : null;
            var externalId = data.TryGetProperty("external_id", out var extProp) ? extProp.GetString() : null;
            var status = data.TryGetProperty("status", out var stProp) ? stProp.GetString()?.ToLowerInvariant() : null;
            var trackingNumber = data.TryGetProperty("tracking_number", out var trkProp) ? trkProp.GetString() : null;
            var trackingUrl = data.TryGetProperty("tracking_url", out var urlProp) ? urlProp.GetString() : null;

            if (string.IsNullOrEmpty(status))
                return Ok(new { received = true });

            // Buscamos la orden por ZipnovaShipmentId o por external_id (Order.Id)
            Models.Order? order = null;
            if (!string.IsNullOrEmpty(shipmentId))
            {
                order = await _context.Orders.FirstOrDefaultAsync(o => o.ZipnovaShipmentId == shipmentId);
            }
            if (order is null && int.TryParse(externalId, out var parsedOrderId))
            {
                order = await _context.Orders.FirstOrDefaultAsync(o => o.Id == parsedOrderId);
            }

            if (order is null)
                return Ok(new { received = true });

            if (!string.IsNullOrEmpty(shipmentId)) order.ZipnovaShipmentId = shipmentId;
            if (!string.IsNullOrEmpty(trackingNumber)) order.TrackingNumber = trackingNumber;
            if (!string.IsNullOrEmpty(trackingUrl)) order.TrackingUrl = trackingUrl;

            // Mapear estados de Zipnova a los estados internos de la tienda
            if (status is "in_transit" or "dispatched" or "picked_up" or "out_for_delivery")
            {
                bool justShipped = order.Status != "Shipped" && order.Status != "Delivered";
                order.Status = "Shipped";
                await _context.SaveChangesAsync();

                if (justShipped)
                    await emailService.SendOrderShippedEmailAsync(order);
            }
            else if (status is "delivered")
            {
                order.Status = "Delivered";
                await _context.SaveChangesAsync();
            }
            else
            {
                await _context.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error procesando webhook de Zipnova");
        }

        // Siempre devolver 200 OK para evitar reintentos infinitos
        return Ok(new { received = true });
    }

    // POST: api/shipping/create-label/{orderId}
    [Authorize(Roles = "Admin")]
    [HttpPost("create-label/{orderId:int}")]
    public async Task<IActionResult> CreateZipnovaLabel(
        int orderId,
        [FromServices] EmailService emailService)
    {
        var order = await _context.Orders
            .Include(o => o.Items)
                .ThenInclude(i => i.Product)
            .FirstOrDefaultAsync(o => o.Id == orderId);

        if (order is null)
            return NotFound(new { message = "Pedido no encontrado." });

        if (!string.IsNullOrEmpty(order.ZipnovaShipmentId) && !string.IsNullOrEmpty(order.TrackingUrl))
        {
            return Ok(new
            {
                shipmentId = order.ZipnovaShipmentId,
                trackingNumber = order.TrackingNumber,
                labelUrl = order.TrackingUrl
            });
        }

        var apiKey = _config["Zippin:ApiKey"];
        var apiSecret = _config["Zippin:ApiSecret"];
        var originId = _config["Zippin:OriginId"];

        if (string.IsNullOrEmpty(apiKey) || string.IsNullOrEmpty(apiSecret) || string.IsNullOrEmpty(originId))
            return BadRequest(new { message = "Faltan configurar las credenciales de Zipnova en el servidor." });

        var digitsOnly = new string(order.PostalCode.Where(char.IsDigit).ToArray());
        var packages = new List<object>();
        decimal declaredValue = 0;

        foreach (var item in order.Items)
        {
            var prod = item.Product;
            declaredValue += item.UnitPrice * item.Quantity;

            for (int i = 0; i < item.Quantity; i++)
            {
                packages.Add(new
                {
                    weight = Math.Max(100, prod?.WeightGrams ?? 500),
                    height = Math.Max(1, prod?.HeightCm ?? 10),
                    width = Math.Max(1, prod?.WidthCm ?? 15),
                    length = Math.Max(1, prod?.LengthCm ?? 20),
                    classification_id = 1
                });
            }
        }

        var client = _httpClientFactory.CreateClient();
        var authBytes = Encoding.UTF8.GetBytes($"{apiKey}:{apiSecret}");
        var authHeader = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(authBytes));

        // 1. Cotizar para obtener el rate_id / servicio vigente para este destino
        var quoteUrl = string.Concat("https://", "api.", "zipnova.com.ar", "/v2/shipments/quote");
        var basePayload = new Dictionary<string, object>
        {
            ["origin_id"] = int.Parse(originId),
            ["declared_value"] = declaredValue,
            ["items"] = packages,
            ["destination"] = new
            {
                name = order.CustomerFullName,
                street = order.Street,
                street_number = order.StreetNumber,
                street_extras = order.FloorApartment ?? "",
                zipcode = digitsOnly,
                city = order.City.Trim(),
                state = order.Province.Trim(),
                document = new string(order.DniOrCuit.Where(char.IsDigit).ToArray()),
                email = order.CustomerEmail,
                phone = order.CustomerPhone
            }
        };

        if (int.TryParse(_config["Zippin:AccountId"], out var accId))
            basePayload["account_id"] = accId;

        using var quoteReq = new HttpRequestMessage(HttpMethod.Post, quoteUrl);
        quoteReq.Headers.Authorization = authHeader;
        quoteReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        quoteReq.Content = new StringContent(JsonSerializer.Serialize(basePayload), Encoding.UTF8, "application/json");

        var quoteRes = await client.SendAsync(quoteReq);
        var quoteJson = await quoteRes.Content.ReadAsStringAsync();

        if (!quoteRes.IsSuccessStatusCode)
        {
            _logger.LogError("Error cotizando previo a crear etiqueta en Zipnova: {Body}", quoteJson);
            return StatusCode(502, new { message = "Zipnova rechazó los datos de destino al cotizar." });
        }

        string? selectedServiceType = "standard_delivery";
        int? selectedCarrierId = null;

        using (var qDoc = JsonDocument.Parse(quoteJson))
        {
            if (qDoc.RootElement.TryGetProperty("results", out var results) &&
                results.ValueKind == JsonValueKind.Array &&
                results.GetArrayLength() > 0)
            {
                // Elegir la tarifa más económica disponible a domicilio
                JsonElement? best = null;
                decimal minPrice = decimal.MaxValue;

                foreach (var r in results.EnumerateArray())
                {
                    var st = r.TryGetProperty("service_type", out var stProp) ? stProp.GetString() : "";
                    if (st is not ("standard_delivery" or "express_delivery")) continue;

                    decimal p = r.TryGetProperty("amounts", out var am) && am.TryGetProperty("price_incl_tax", out var pv)
                        ? pv.GetDecimal()
                        : decimal.MaxValue;

                    if (p < minPrice)
                    {
                        minPrice = p;
                        best = r;
                    }
                }

                if (best.HasValue)
                {
                    selectedServiceType = best.Value.GetProperty("service_type").GetString();
                    if (best.Value.TryGetProperty("carrier", out var cObj) && cObj.TryGetProperty("id", out var cId))
                        selectedCarrierId = cId.GetInt32();
                }
            }
        }

        // 2. Crear el envío definitivo en Zipnova (POST /v2/shipments)
        basePayload["external_id"] = order.Id.ToString();
        basePayload["service_type"] = selectedServiceType ?? "standard_delivery";
        if (selectedCarrierId.HasValue)
            basePayload["carrier_id"] = selectedCarrierId.Value;

        var createUrl = string.Concat("https://", "api.", "zipnova.com.ar", "/v2/shipments");
        using var createReq = new HttpRequestMessage(HttpMethod.Post, createUrl);
        createReq.Headers.Authorization = authHeader;
        createReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        createReq.Content = new StringContent(JsonSerializer.Serialize(basePayload), Encoding.UTF8, "application/json");

        var createRes = await client.SendAsync(createReq);
        var createJson = await createRes.Content.ReadAsStringAsync();

        if (!createRes.IsSuccessStatusCode)
        {
            _logger.LogError("Error creando envío en Zipnova: {Body}", createJson);
            return StatusCode(502, new { message = "No se pudo generar la etiqueta en Zipnova.", detail = createJson });
        }

        using var cDoc = JsonDocument.Parse(createJson);
        var root = cDoc.RootElement;

        var shipmentId = root.TryGetProperty("id", out var sId) ? sId.ToString() : null;
        var trackingNumber = root.TryGetProperty("tracking_number", out var tNum) ? tNum.GetString() : null;
        var trackingUrl = root.TryGetProperty("tracking_url", out var tUrl) ? tUrl.GetString() : null;

        string? labelBase64 = null;
        if (!string.IsNullOrEmpty(shipmentId))
        {
            var docUrl = string.Concat("https://", "api.", "zipnova.com.ar", $"/v2/shipments/{shipmentId}/documentation?what=label&format=pdf");
            using var docReq = new HttpRequestMessage(HttpMethod.Get, docUrl);
            docReq.Headers.Authorization = authHeader;
            docReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var docRes = await client.SendAsync(docReq);
            if (docRes.IsSuccessStatusCode)
            {
                var docJson = await docRes.Content.ReadAsStringAsync();
                using var dDoc = JsonDocument.Parse(docJson);
                if (dDoc.RootElement.TryGetProperty("body", out var bodyProp))
                    labelBase64 = bodyProp.GetString();
            }
        }

        order.ZipnovaShipmentId = shipmentId;
        order.TrackingNumber = trackingNumber;
        order.TrackingUrl = trackingUrl;
        order.Status = "Shipped";

        await _context.SaveChangesAsync();
        await emailService.SendOrderShippedEmailAsync(order);

        return Ok(new
        {
            shipmentId,
            trackingNumber,
            labelBase64,
            labelUrl = trackingUrl
        });
    }


}
