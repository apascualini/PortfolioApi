using System.Globalization;
using System.Text;
using System.Text.Json;
using PortfolioApi.Models;

namespace PortfolioApi.Services;

public class EmailService
{
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<EmailService> _logger;

    public EmailService(
        IConfiguration config,
        IHttpClientFactory httpClientFactory,
        ILogger<EmailService> logger)
    {
        _config = config;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<bool> SendEmailAsync(string toEmail, string toName, string subject, string htmlContent)
    {
        var brevoApiKey = _config["Brevo:ApiKey"];
        var senderEmail = _config["Brevo:SenderEmail"] ?? "pascualini@gmail.com";
        var storeName = _config["Brevo:SenderName"] ?? "Mi Tienda";

        if (string.IsNullOrEmpty(brevoApiKey))
        {
            _logger.LogWarning("Brevo:ApiKey no configurado. Email omitido para {Email} ({Subject})", toEmail, subject);
            return false;
        }

        try
        {
            var client = _httpClientFactory.CreateClient();
            var url = string.Concat("https://", "api.", "brevo.com", "/v3/smtp/email");

            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Add("api-key", brevoApiKey);
            req.Content = new StringContent(JsonSerializer.Serialize(new
            {
                sender = new { name = storeName, email = senderEmail },
                to = new[] { new { email = toEmail, name = toName } },
                subject,
                htmlContent
            }), Encoding.UTF8, "application/json");

            var res = await client.SendAsync(req);
            if (!res.IsSuccessStatusCode)
            {
                var err = await res.Content.ReadAsStringAsync();
                _logger.LogError("Error Brevo ({StatusCode}) enviando a {Email}: {Error}", res.StatusCode, toEmail, err);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Excepción enviando email vía Brevo a {Email}", toEmail);
            return false;
        }
    }

    public Task<bool> SendOtpEmailAsync(string toEmail, string toName, string code)
    {
        var html = $@"
            <div style='font-family: Arial, sans-serif; max-width: 480px; margin: 0 auto; padding: 24px; border: 1px solid #e2e8f0; border-radius: 12px;'>
                <h2 style='color: #0f172a; margin-top: 0;'>Código de verificación</h2>
                <p style='color: #475569;'>Hola <strong>{toName}</strong>,</p>
                <p style='color: #475569;'>Ingresá este código para continuar en la tienda:</p>
                <div style='background: #f1f5f9; padding: 16px; text-align: center; border-radius: 8px; margin: 20px 0;'>
                    <span style='font-size: 28px; font-weight: bold; letter-spacing: 6px; color: #4f46e5;'>{code}</span>
                </div>
                <p style='font-size: 12px; color: #94a3b8;'>Vence en 10 minutos.</p>
            </div>";

        return SendEmailAsync(toEmail, toName, $"Tu código de acceso: {code}", html);
    }

    public Task<bool> SendOrderApprovedEmailAsync(Order order)
    {
        var arCulture = new CultureInfo("es-AR");
        var rows = new StringBuilder();
        foreach (var item in order.Items)
        {
            var prodName = item.Product?.Name ?? $"Producto #{item.ProductId}";
            var subtotal = (item.Quantity * item.UnitPrice).ToString("C2", arCulture);
            rows.Append($"<tr><td style='padding: 8px 0; border-bottom: 1px solid #f1f5f9;'>{item.Quantity}x {prodName}</td><td style='padding: 8px 0; border-bottom: 1px solid #f1f5f9; text-align: right; font-weight: bold;'>{subtotal}</td></tr>");
        }

        var frontendUrl = (_config["FrontendUrl"] ?? "https://vercel.app").TrimEnd('/');
        var html = $@"
            <div style='font-family: Arial, sans-serif; max-width: 540px; margin: 0 auto; padding: 24px; border: 1px solid #e2e8f0; border-radius: 12px;'>
                <h2 style='color: #059669; margin-top: 0;'>✅ ¡Pago aprobado! Pedido #{order.Id}</h2>
                <p style='color: #475569;'>Hola <strong>{order.CustomerFullName}</strong>, recibimos tu pago correctamente y ya estamos preparando tu pedido.</p>
                
                <table style='width: 100%; border-collapse: collapse; margin: 16px 0; font-size: 14px; color: #334155;'>
                    {rows}
                    <tr>
                        <td style='padding: 8px 0; color: #64748b;'>Envío ({order.Province})</td>
                        <td style='padding: 8px 0; text-align: right;'>{order.ShippingCost.ToString("C2", arCulture)}</td>
                    </tr>
                    <tr>
                        <td style='padding-top: 12px; font-weight: bold; font-size: 16px;'>Total abonado</td>
                        <td style='padding-top: 12px; text-align: right; font-weight: bold; font-size: 16px; color: #0f172a;'>{order.TotalAmount.ToString("C2", arCulture)}</td>
                    </tr>
                </table>

                <div style='background: #f8fafc; padding: 12px 16px; border-radius: 8px; font-size: 13px; color: #475569; margin-top: 16px;'>
                    <strong>Dirección de entrega:</strong><br/>
                    {order.Street} {order.StreetNumber} {order.FloorApartment}, CP {order.PostalCode}, {order.City}, {order.Province}
                </div>

                <div style='margin-top: 24px; text-align: center;'>
                    <a href='{frontendUrl}/mis-pedidos' style='background: #4f46e5; color: #ffffff; text-decoration: none; padding: 12px 24px; border-radius: 8px; font-weight: bold; font-size: 14px; display: inline-block;'>
                        Seguir mi pedido
                    </a>
                </div>
            </div>";

        return SendEmailAsync(order.CustomerEmail, order.CustomerFullName, $"Confirmación de compra - Pedido #{order.Id}", html);
    }

    public Task<bool> SendOrderShippedEmailAsync(Order order)
    {
        var frontendUrl = (_config["FrontendUrl"] ?? "https://vercel.app").TrimEnd('/');

        var trackingHtml = !string.IsNullOrEmpty(order.TrackingNumber)
            ? $"<p><strong>Código de seguimiento:</strong> {order.TrackingNumber} {(string.IsNullOrEmpty(order.TrackingUrl) ? "" : $"— <a href='{order.TrackingUrl}'>Seguir envío en el correo</a>")}</p>"
            : "";

        var html = $@"
            <div style='font-family: Arial, sans-serif; max-width: 540px; margin: 0 auto; padding: 24px; border: 1px solid #e2e8f0; border-radius: 12px;'>
                <h2 style='color: #0284c7; margin-top: 0;'>🚚 ¡Tu pedido #{order.Id} está en camino!</h2>
                <p style='color: #475569;'>Hola <strong>{order.CustomerFullName}</strong>, te avisamos que tu compra ya fue despachada hacia tu domicilio:</p>
                {trackingHtml}

                <div style='background: #f0f9ff; padding: 14px 16px; border-radius: 8px; font-size: 14px; color: #0369a1; margin: 16px 0;'>
                    <strong>Destino:</strong> {order.Street} {order.StreetNumber} {order.FloorApartment}, CP {order.PostalCode} ({order.City}, {order.Province})
                </div>

                <div style='margin-top: 24px; text-align: center;'>
                    <a href='{frontendUrl}/mis-pedidos' style='background: #0f172a; color: #ffffff; text-decoration: none; padding: 12px 24px; border-radius: 8px; font-weight: bold; font-size: 14px; display: inline-block;'>
                        Ver detalle en Mis Compras
                    </a>
                </div>
            </div>";

        return SendEmailAsync(order.CustomerEmail, order.CustomerFullName, $"¡Tu pedido #{order.Id} fue despachado!", html);
    }
}
