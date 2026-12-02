using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PortfolioApi.Data;
using PortfolioApi.DTOs;
using PortfolioApi.Models;
using PortfolioApi.Services;

namespace PortfolioApi.Controllers;

[ApiController]
[Route("api/[controller]")]
public class CheckoutController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<CheckoutController> _logger;

    private readonly EmailService _emailService;

    public CheckoutController(
        AppDbContext context,
        IConfiguration config,
        IHttpClientFactory httpClientFactory,
        ILogger<CheckoutController> logger,
        EmailService emailService)
    {
        _context = context;
        _config = config;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _emailService = emailService;
    }

    // POST: api/checkout
    [Authorize(Roles = "Customer")]
    [HttpPost]
    public async Task<ActionResult<CheckoutResponse>> CreateOrder(CreateCheckoutRequest request)
    {
        var customerIdStr = User.FindFirstValue(System.Security.Claims.ClaimTypes.NameIdentifier);
        var verifiedEmail = User.FindFirstValue(System.Security.Claims.ClaimTypes.Email);
        int.TryParse(customerIdStr, out var customerId);


        var accessToken = _config["MercadoPago:AccessToken"]
            ?? throw new InvalidOperationException("MercadoPago:AccessToken is missing.");

        var productIds = request.Items.Select(i => i.ProductId).Distinct().ToList();
        var products = await _context.Products
            .Where(p => productIds.Contains(p.Id) && p.IsActive)
            .ToDictionaryAsync(p => p.Id);

        if (products.Count != productIds.Count)
            return BadRequest(new { message = "Uno o más productos no están disponibles." });

        var orderItems = new List<OrderItem>();
        var mpItems = new List<object>();
        decimal itemsTotal = 0;

        foreach (var item in request.Items)
        {
            var product = products[item.ProductId];
            if (product.Stock < item.Quantity)
                return BadRequest(new { message = $"Stock insuficiente para '{product.Name}'. Disponible: {product.Stock}." });

            orderItems.Add(new OrderItem
            {
                ProductId = product.Id,
                Quantity = item.Quantity,
                UnitPrice = product.Price
            });

            // En Orders API los montos van formateados como string decimal con punto ("1500.00")
            mpItems.Add(new
            {
                external_code = product.Id.ToString(),
                title = product.Name,
                quantity = item.Quantity,
                unit_price = product.Price.ToString("F2", CultureInfo.InvariantCulture)
            });

            itemsTotal += product.Price * item.Quantity;
        }

        if (request.ShippingCost > 0)
        {
            mpItems.Add(new
            {
                external_code = "SHIPPING",
                title = "Costo de envío",
                quantity = 1,
                unit_price = request.ShippingCost.ToString("F2", CultureInfo.InvariantCulture)
            });
        }

        decimal totalAmount = itemsTotal + request.ShippingCost;

        // 1. Guardar la orden pendiente en PostgreSQL
        var order = new Order
        {
            CustomerFullName = request.CustomerFullName.Trim(),
            CustomerPhone = request.CustomerPhone.Trim(),
            DniOrCuit = request.DniOrCuit.Trim(),
            TaxCondition = request.TaxCondition.Trim(),
            Street = request.Street.Trim(),
            StreetNumber = request.StreetNumber.Trim(),
            FloorApartment = request.FloorApartment?.Trim(),
            PostalCode = request.PostalCode.Trim(),
            City = request.City.Trim(),
            Province = request.Province.Trim(),
            ShippingCost = request.ShippingCost,
            TotalAmount = totalAmount,
            PaymentMethod = "MercadoPago",
            Status = "Pending",
            Items = orderItems,
            CustomerId = customerId > 0 ? customerId : null,
            CustomerEmail = verifiedEmail ?? request.CustomerEmail.Trim().ToLowerInvariant(),
        };

        _context.Orders.Add(order);
        await _context.SaveChangesAsync();

        // 2. Construir el payload oficial para POST https://api.mercadopago.com/v1/orders
        var configuredFrontend = _config["FrontendUrl"] ?? "";
        var safeFrontendUrl = configuredFrontend.Contains("localhost") || string.IsNullOrWhiteSpace(configuredFrontend)
            ? "https://vercel.app"
            : configuredFrontend.TrimEnd('/');

        var mpPayload = new
        {
            type = "online",
            processing_mode = "manual", // Obligatorio "manual" para Checkout Pro (devuelve checkout_url)
            total_amount = totalAmount.ToString("F2", CultureInfo.InvariantCulture),
            external_reference = order.Id.ToString(),
            description = $"Pedido #{order.Id}",
            payer = new
            {
                email = order.CustomerEmail
            },
            items = mpItems,
            config = new
            {
                online = new
                {
                    success_url = $"{safeFrontendUrl}/checkout/success?orderId={order.Id}",
                    failure_url = $"{safeFrontendUrl}/checkout/failure?orderId={order.Id}",
                    pending_url = $"{safeFrontendUrl}/checkout/pending?orderId={order.Id}",
                    auto_return = "approved"
                }
            }
        };

        var client = _httpClientFactory.CreateClient();
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "https://api.mercadopago.com/v1/orders");
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        // Header obligatorio en Orders API para evitar cobros duplicados
        httpRequest.Headers.Add("X-Idempotency-Key", $"order-{order.Id}-{Guid.NewGuid()}");
        httpRequest.Content = new StringContent(
            JsonSerializer.Serialize(mpPayload),
            Encoding.UTF8,
            "application/json");

        var response = await client.SendAsync(httpRequest);
        var responseJson = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("Mercado Pago Orders API error ({StatusCode}): {Response}", response.StatusCode, responseJson);
            return StatusCode((int)response.StatusCode, new { message = "Error al crear la orden en Mercado Pago.", detail = responseJson });
        }

        using var doc = JsonDocument.Parse(responseJson);
        var root = doc.RootElement;

        var mpOrderId = root.GetProperty("id").GetString() ?? string.Empty;
        var checkoutUrl = root.GetProperty("checkout_url").GetString() ?? string.Empty;

        // Guardamos el ID de la Order de Mercado Pago (ej. ORDTST01...)
        order.MercadoPagoPreferenceId = mpOrderId;
        await _context.SaveChangesAsync();

        return Ok(new CheckoutResponse(order.Id, mpOrderId, checkoutUrl));
    }

    // POST: api/checkout/webhook
    [HttpPost("webhook")]
    public async Task<IActionResult> Webhook(
        [FromQuery] string? type,
        [FromQuery] string? topic,
        [FromQuery] string? id,
        [FromQuery(Name = "data.id")] string? dataId)
    {
        var accessToken = _config["MercadoPago:AccessToken"];
        if (string.IsNullOrEmpty(accessToken))
            return Ok();

        using var reader = new StreamReader(Request.Body);
        var rawBody = await reader.ReadToEndAsync();
        _logger.LogInformation("MP Webhook received | Query: {Query} | Body: {Body}", Request.QueryString, rawBody);

        string? eventType = type ?? topic;
        string? mpOrderId = dataId ?? id;

        if (!string.IsNullOrWhiteSpace(rawBody))
        {
            try
            {
                using var bodyDoc = JsonDocument.Parse(rawBody);
                var rootBody = bodyDoc.RootElement;

                if (string.IsNullOrEmpty(eventType))
                {
                    if (rootBody.TryGetProperty("type", out var t)) eventType = t.GetString();
                    else if (rootBody.TryGetProperty("topic", out var top)) eventType = top.GetString();
                }

                if (string.IsNullOrEmpty(mpOrderId) &&
                    rootBody.TryGetProperty("data", out var d) &&
                    d.TryGetProperty("id", out var dId))
                {
                    mpOrderId = dId.ToString();
                }
            }
            catch
            {
                // Ignore non-JSON bodies during simulation
            }
        }

        // Always return 200 OK to Mercado Pago simulator/retries even if it's a dummy test ID
        if (eventType != "order" || string.IsNullOrWhiteSpace(mpOrderId))
            return Ok(new { received = true });

        await SyncOrderStatusAsync(mpOrderId, accessToken);
        return Ok(new { received = true });
    }

    // Reusable helper: queries Mercado Pago directly and updates PostgreSQL + Stock
    [NonAction]
    public async Task SyncOrderStatusAsync(string mpOrderId, string accessToken)
    {
        try
        {
            var client = _httpClientFactory.CreateClient();

            var mpOrderUrl = string.Concat("https://", "api.", "mercadopago.com", "/v1/orders/", mpOrderId);
            using var getReq = new HttpRequestMessage(HttpMethod.Get, mpOrderUrl);

            getReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            var mpRes = await client.SendAsync(getReq);
            if (!mpRes.IsSuccessStatusCode)
            {
                // Dummy IDs from MP's webhook simulator return 404 here—log and exit cleanly with 200 OK
                _logger.LogWarning("MP Order {MpOrderId} not found or invalid ({StatusCode}).", mpOrderId, mpRes.StatusCode);
                return;
            }

            var mpJson = await mpRes.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(mpJson);
            var root = doc.RootElement;

            var status = root.GetProperty("status").GetString();
            var externalRef = root.TryGetProperty("external_reference", out var extProp)
                ? extProp.GetString()
                : null;

            if (!int.TryParse(externalRef, out var orderId))
                return;

            await using var transaction = await _context.Database.BeginTransactionAsync();

            var order = await _context.Orders
                .Include(o => o.Items)
                .ThenInclude(i => i.Product)
                .FirstOrDefaultAsync(o => o.Id == orderId);

            if (order is null || order.Status == "Approved")
                return;

            if (root.TryGetProperty("transactions", out var txProp) &&
                txProp.TryGetProperty("payments", out var paymentsArr) &&
                paymentsArr.ValueKind == JsonValueKind.Array &&
                paymentsArr.GetArrayLength() > 0 &&
                paymentsArr[0].TryGetProperty("id", out var payIdProp))
            {
                order.MercadoPagoPaymentId = payIdProp.GetString();
            }

            bool processedOrPaid = false;

            if (status is "processed" or "paid")
            {
                order.Status = "Approved";

                foreach (var item in order.Items)
                {
                    var product = await _context.Products.FindAsync(item.ProductId);
                    if (product is not null)
                    {
                        product.Stock = Math.Max(0, product.Stock - item.Quantity);
                    }
                }
                processedOrPaid = true;
            }
            else if (status is "failed" or "canceled" or "expired")
            {
                order.Status = "Rejected";
            }

            await _context.SaveChangesAsync();
            await transaction.CommitAsync();

            if (processedOrPaid)
            {
                // Disparar email de confirmación al comprador
                await _emailService.SendOrderApprovedEmailAsync(order);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error syncing MP Order {MpOrderId}", mpOrderId);
        }
    }

    // POST: api/checkout/retry/{orderId}
    [Authorize(Roles = "Customer")]
    [HttpPost("retry/{orderId:int}")]
    public async Task<ActionResult<CheckoutResponse>> RetryPayment(int orderId)
    {
        var customerIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var email = User.FindFirstValue(ClaimTypes.Email)?.ToLowerInvariant();
        int.TryParse(customerIdStr, out var customerId);

        var order = await _context.Orders
            .Include(o => o.Items)
                .ThenInclude(i => i.Product)
            .FirstOrDefaultAsync(o => o.Id == orderId &&
                ((customerId > 0 && o.CustomerId == customerId) ||
                 (!string.IsNullOrEmpty(email) && o.CustomerEmail == email)));

        if (order is null)
            return NotFound(new { message = "Pedido no encontrado." });

        if (order.Status != "Pending")
            return BadRequest(new { message = "Solo se pueden pagar pedidos en estado pendiente." });

        // Validar que siga habiendo stock disponible antes de mandar a pagar
        foreach (var item in order.Items)
        {
            if (item.Product is null || !item.Product.IsActive || item.Product.Stock < item.Quantity)
                return BadRequest(new { message = $"Sin stock suficiente para {item.Product?.Name ?? "un producto"}." });
        }

        var accessToken = _config["MercadoPago:AccessToken"]
            ?? throw new InvalidOperationException("MercadoPago:AccessToken is missing.");

        var client = _httpClientFactory.CreateClient();

        // 1. Si ya existe una orden en Mercado Pago, intentamos recuperar su checkout_url vigente
        if (!string.IsNullOrEmpty(order.MercadoPagoPreferenceId))
        {
            var getUrl = string.Concat("https://", "api.", "mercadopago.com", "/v1/orders/", order.MercadoPagoPreferenceId);
            using var getReq = new HttpRequestMessage(HttpMethod.Get, getUrl);
            getReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            var getRes = await client.SendAsync(getReq);
            if (getRes.IsSuccessStatusCode)
            {
                var getJson = await getRes.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(getJson);
                var status = doc.RootElement.GetProperty("status").GetString();

                if (status is "created" or "action_required" or "pending" &&
                    doc.RootElement.TryGetProperty("checkout_url", out var urlProp) &&
                    !string.IsNullOrEmpty(urlProp.GetString()))
                {
                    return Ok(new CheckoutResponse(order.Id, order.MercadoPagoPreferenceId, urlProp.GetString()!));
                }
            }
        }

        // 2. Si no tenía URL o expiró, creamos una nueva orden en Mercado Pago para este mismo pedido
        var safeFrontendUrl = (_config["FrontendUrl"] ?? "https://vercel.app").TrimEnd('/');

        var mpItems = order.Items.Select(i => new
        {
            id = i.ProductId.ToString(),
            title = i.Product?.Name ?? $"Producto #{i.ProductId}",
            quantity = i.Quantity,
            unit_price = i.UnitPrice.ToString("F2", CultureInfo.InvariantCulture)
        }).ToList();

        if (order.ShippingCost > 0)
        {
            mpItems.Add(new
            {
                id = "SHIPPING",
                title = $"Envío ({order.Province})",
                quantity = 1,
                unit_price = order.ShippingCost.ToString("F2", CultureInfo.InvariantCulture)
            });
        }

        var mpPayload = new
        {
            type = "online",
            processing_mode = "manual",
            total_amount = order.TotalAmount.ToString("F2", CultureInfo.InvariantCulture),
            external_reference = order.Id.ToString(),
            description = $"Pedido #{order.Id}",
            payer = new { email = order.CustomerEmail },
            items = mpItems,
            config = new
            {
                online = new
                {
                    success_url = $"{safeFrontendUrl}/checkout/success?orderId={order.Id}",
                    failure_url = $"{safeFrontendUrl}/checkout/failure?orderId={order.Id}",
                    pending_url = $"{safeFrontendUrl}/checkout/pending?orderId={order.Id}",
                    auto_return = "approved"
                }
            }
        };

        var postUrl = string.Concat("https://", "api.", "mercadopago.com", "/v1/orders");
        using var postReq = new HttpRequestMessage(HttpMethod.Post, postUrl);
        postReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        postReq.Headers.Add("X-Idempotency-Key", Guid.NewGuid().ToString());
        postReq.Content = new StringContent(JsonSerializer.Serialize(mpPayload), Encoding.UTF8, "application/json");

        var postRes = await client.SendAsync(postReq);
        var postJson = await postRes.Content.ReadAsStringAsync();

        if (!postRes.IsSuccessStatusCode)
            return StatusCode(502, new { message = "No se pudo generar el enlace de pago en Mercado Pago." });

        using var createdDoc = JsonDocument.Parse(postJson);
        order.MercadoPagoPreferenceId = createdDoc.RootElement.GetProperty("id").GetString();
        var newCheckoutUrl = createdDoc.RootElement.GetProperty("checkout_url").GetString()!;

        await _context.SaveChangesAsync();

        return Ok(new CheckoutResponse(order.Id, order.MercadoPagoPaymentId?? "", newCheckoutUrl));
    }


}