using System.Net.Http.Json;
using System.Text;

namespace Expertise.Infrastructure.Portal;

public record PortalSendResult(bool Success, string? ReceiptNumber, string? Error);

/// <summary>
/// Шлюз к государственному Порталу. Официальной спецификации пока нет (п. 13 ТЗ),
/// поэтому вся интеграция спрятана за этим интерфейсом: когда спецификация появится,
/// будет написана новая реализация, а остальная система не изменится.
/// </summary>
public interface IPortalGateway
{
    Task<PortalSendResult> SendAsync(Guid correlationId, string messageType, string payloadJson,
        CancellationToken ct = default);
}

/// <summary>Реализация для учебного стенда FakePortal.</summary>
public class HttpPortalGateway(HttpClient http) : IPortalGateway
{
    private record Receipt(string ReceiptNumber);

    public async Task<PortalSendResult> SendAsync(Guid correlationId, string messageType, string payloadJson,
        CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"api/v1/messages/{messageType}")
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Correlation-Id", correlationId.ToString());

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                return new PortalSendResult(false, null, $"Портал ответил {(int)response.StatusCode} {response.ReasonPhrase}");

            var receipt = await response.Content.ReadFromJsonAsync<Receipt>(ct);
            return new PortalSendResult(true, receipt?.ReceiptNumber, null);
        }
        catch (HttpRequestException ex)
        {
            return new PortalSendResult(false, null, $"Портал недоступен: {ex.Message}");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new PortalSendResult(false, null, "Превышено время ожидания ответа Портала.");
        }
    }
}
