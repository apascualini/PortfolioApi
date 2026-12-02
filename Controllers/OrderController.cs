using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PortfolioApi.Data;
using PortfolioApi.DTOs;
using PortfolioApi.Services;
using System.Security.Claims;

namespace PortfolioApi.Controllers;

[ApiController]
[Route("api/[controller]")]
public class OrdersController : ControllerBase
{
    private readonly AppDbContext _context;

    private readonly EmailService _emailService;

    private static readonly HashSet<string> ValidStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Pending",
        "Approved",
        "Preparing",
        "Shipped",
        "Delivered",
        "Rejected",
        "Cancelled"
    };

    public OrdersController(AppDbContext context, EmailService emailService)
    {
        _context = context;
        _emailService = emailService;
    }

    // GET: api/orders?status=Approved&search=perez&page=1&pageSize=20
    // Solo Admin: lista ventas filtrables por estado (ej. Approved para ver lo pendiente de despachar)
    [Authorize(Roles = "Admin")]
    [HttpGet]
    public async Task<ActionResult<PagedResult<OrderSummaryDto>>> GetOrders(
        [FromQuery] string? status,
        [FromQuery] string? search,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = _context.Orders
            .AsNoTracking()
            .AsQueryable();

        if (!string.IsNullOrWhiteSpace(status))
        {
            var normalizedStatus = status.Trim();
            query = query.Where(o => o.Status.ToLower() == normalizedStatus.ToLower());
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLower();
            bool isOrderId = int.TryParse(term.TrimStart('#'), out var parsedId);

            query = query.Where(o =>
                (isOrderId && o.Id == parsedId) ||
                o.CustomerFullName.ToLower().Contains(term) ||
                o.CustomerEmail.ToLower().Contains(term) ||
                o.DniOrCuit.Contains(term));
        }

        var totalCount = await query.CountAsync();

        var items = await query
            .OrderByDescending(o => o.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(o => new OrderSummaryDto(
                o.Id,
                o.CustomerFullName,
                o.CustomerEmail,
                o.CustomerPhone,
                o.DniOrCuit,
                o.Province,
                o.City,
                o.TotalAmount,
                o.Status,
                o.CreatedAt
            ))
            .ToListAsync();

        return Ok(new PagedResult<OrderSummaryDto>(items, totalCount, page, pageSize));
    }

    // GET: api/orders/5
    // Solo Admin: devuelve DNI/CUIT, condición fiscal, dirección exacta e ítems para armar el paquete y facturar
    [Authorize(Roles = "Admin")]
    [HttpGet("{id:int}")]
    public async Task<ActionResult<OrderDetailDto>> GetOrderDetail(int id)
    {
        var order = await _context.Orders
            .AsNoTracking()
            .Include(o => o.Items)
                .ThenInclude(i => i.Product)
            .FirstOrDefaultAsync(o => o.Id == id);

        if (order is null)
            return NotFound(new { message = $"Pedido #{id} no encontrado." });

        var itemDtos = order.Items.Select(i => new OrderItemDetailDto(
            i.ProductId,
            i.Product?.Name ?? $"Producto #{i.ProductId}",
            i.Quantity,
            i.UnitPrice,
            i.Quantity * i.UnitPrice
        ));

        return Ok(new OrderDetailDto(
            order.Id,
            order.CustomerFullName,
            order.CustomerEmail,
            order.CustomerPhone,
            order.DniOrCuit,
            order.TaxCondition,
            order.Street,
            order.StreetNumber,
            order.FloorApartment,
            order.PostalCode,
            order.City,
            order.Province,
            order.ShippingCost,
            order.TotalAmount,
            order.PaymentMethod,
            order.Status,
            order.MercadoPagoPreferenceId,
            order.MercadoPagoPaymentId,
            order.CreatedAt,
            itemDtos
        ));
    }

    // PATCH: api/orders/5/status
    // Solo Admin: permite marcar el pedido como "Preparing", "Shipped", "Delivered" o "Cancelled"
    [Authorize(Roles = "Admin")]
    [HttpPatch("{id:int}/status")]
    public async Task<IActionResult> UpdateOrderStatus(int id, UpdateOrderStatusDto dto)
    {
        var matchedStatus = ValidStatuses.FirstOrDefault(s =>
            s.Equals(dto.Status.Trim(), StringComparison.OrdinalIgnoreCase));

        if (matchedStatus is null)
        {
            return BadRequest(new
            {
                message = "Estado inválido.",
                allowedStatuses = ValidStatuses
            });
        }

        var order = await _context.Orders
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Id == id);

        if (order is null)
            return NotFound(new { message = $"Pedido #{id} no encontrado." });

        // Si cancelás manualmente un pedido que ya había descontado stock, devolvemos el stock
        if (matchedStatus == "Cancelled" &&
            order.Status is "Approved" or "Preparing")
        {
            foreach (var item in order.Items)
            {
                var product = await _context.Products.FindAsync(item.ProductId);
                if (product is not null)
                {
                    product.Stock += item.Quantity;
                }
            }
        }

        bool justShipped = matchedStatus == "Shipped" && order.Status != "Shipped";
        order.Status = matchedStatus;
        await _context.SaveChangesAsync();

        if (justShipped)
        {
            await _emailService.SendOrderShippedEmailAsync(order);
        }

        return Ok(new { id = order.Id, status = order.Status });
    }


    [HttpGet("{id:int}/public")]
    public async Task<ActionResult<PublicOrderStatusDto>> GetPublicOrderStatus(
        int id,
        [FromQuery] string email,
        [FromServices] IConfiguration config,
        [FromServices] IHttpClientFactory httpClientFactory)
    {
        if (string.IsNullOrWhiteSpace(email))
            return BadRequest(new { message = "El email es requerido para consultar el pedido." });

        var normalizedEmail = email.Trim().ToLowerInvariant();

        var order = await _context.Orders
            .Include(o => o.Items)
                .ThenInclude(i => i.Product)
            .FirstOrDefaultAsync(o => o.Id == id && o.CustomerEmail == normalizedEmail);

        if (order is null)
            return NotFound(new { message = "Pedido no encontrado." });

        // Fallback: if still Pending, verify directly with Mercado Pago API right now
        if (order.Status == "Pending" && !string.IsNullOrEmpty(order.MercadoPagoPreferenceId))
        {
            var accessToken = config["MercadoPago:AccessToken"];
            if (!string.IsNullOrEmpty(accessToken))
            {
                var client = httpClientFactory.CreateClient();

                var mpOrderUrl = string.Concat("https://", "api.", "mercadopago.com", "/v1/orders/", order.MercadoPagoPreferenceId);
                using var req = new HttpRequestMessage(HttpMethod.Get, mpOrderUrl);
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

                var res = await client.SendAsync(req);
                if (res.IsSuccessStatusCode)
                {
                    var json = await res.Content.ReadAsStringAsync();
                    using var doc = System.Text.Json.JsonDocument.Parse(json);
                    var mpStatus = doc.RootElement.GetProperty("status").GetString();

                    if (mpStatus is "processed" or "paid")
                    {
                        order.Status = "Approved";
                        foreach (var item in order.Items)
                        {
                            var product = await _context.Products.FindAsync(item.ProductId);
                            if (product is not null)
                                product.Stock = Math.Max(0, product.Stock - item.Quantity);
                        }
                        await _context.SaveChangesAsync();
                    }
                }
            }
        }

        var itemDtos = order.Items.Select(i => new OrderItemDetailDto(
            i.ProductId,
            i.Product?.Name ?? $"Producto #{i.ProductId}",
            i.Quantity,
            i.UnitPrice,
            i.Quantity * i.UnitPrice
        ));

        return Ok(new PublicOrderStatusDto(
            order.Id,
            order.Status,
            order.TotalAmount,
            order.CreatedAt,
            itemDtos
        ));
    }


    // GET: api/orders/my-orders
    // Solo Cliente logueado: devuelve su historial de compras con detalle de ítems y envío
    [Authorize(Roles = "Customer")]
    [HttpGet("my-orders")]
    public async Task<ActionResult<IEnumerable<OrderDetailDto>>> GetMyOrders()
    {
        var customerIdStr = User.FindFirstValue(System.Security.Claims.ClaimTypes.NameIdentifier);
        var email = User.FindFirstValue(System.Security.Claims.ClaimTypes.Email)?.ToLowerInvariant();
        int.TryParse(customerIdStr, out var customerId);

        var orders = await _context.Orders
            .AsNoTracking()
            .Include(o => o.Items)
                .ThenInclude(i => i.Product)
            .Where(o => (customerId > 0 && o.CustomerId == customerId) ||
                        (!string.IsNullOrEmpty(email) && o.CustomerEmail == email))
            .OrderByDescending(o => o.CreatedAt)
            .ToListAsync();

        var result = orders.Select(order => new OrderDetailDto(
            order.Id,
            order.CustomerFullName,
            order.CustomerEmail,
            order.CustomerPhone,
            order.DniOrCuit,
            order.TaxCondition,
            order.Street,
            order.StreetNumber,
            order.FloorApartment,
            order.PostalCode,
            order.City,
            order.Province,
            order.ShippingCost,
            order.TotalAmount,
            order.PaymentMethod,
            order.Status,
            order.MercadoPagoPreferenceId,
            order.MercadoPagoPaymentId,
            order.CreatedAt,
            order.Items.Select(i => new OrderItemDetailDto(
                i.ProductId,
                i.Product?.Name ?? $"Producto #{i.ProductId}",
                i.Quantity,
                i.UnitPrice,
                i.Quantity * i.UnitPrice
            ))
        ));

        return Ok(result);
    }


    // DELETE: api/orders/my-orders/{id}
    [Authorize(Roles = "Customer")]
    [HttpDelete("my-orders/{id:int}")]
    public async Task<IActionResult> DeleteMyPendingOrder(int id)
    {
        var customerIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var email = User.FindFirstValue(ClaimTypes.Email)?.ToLowerInvariant();
        int.TryParse(customerIdStr, out var customerId);

        var order = await _context.Orders
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Id == id &&
                ((customerId > 0 && o.CustomerId == customerId) ||
                 (!string.IsNullOrEmpty(email) && o.CustomerEmail == email)));

        if (order is null)
            return NotFound(new { message = "Pedido no encontrado." });

        if (order.Status != "Pending")
            return BadRequest(new { message = "Solo se pueden eliminar pedidos que estén pendientes de pago." });

        _context.OrderItems.RemoveRange(order.Items);
        _context.Orders.Remove(order);
        await _context.SaveChangesAsync();

        return NoContent();
    }


}
