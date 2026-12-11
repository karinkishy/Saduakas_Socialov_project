using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// FakePortal — имитация государственного Портала для учебного стенда.
// Настоящей спецификации нет (п. 13 ТЗ), поэтому здесь минимальный контракт:
//   POST /api/v1/messages/{type}  + заголовок X-Correlation-Id  → квитанция
//   GET  /api/v1/messages                                      → что получено
// Чтобы показать повторную отправку, часть запросов специально завершается ошибкой 503.
// Долю сбоев можно менять на лету: на странице http://localhost:5300/ или
//   POST /admin/failure-rate?value=1   (1 = все запросы падают, 0 = сбоев нет)

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

var state = new PortalState { FailureRate = builder.Configuration.GetValue("FailureRate", 0.3) };
var received = new ConcurrentDictionary<Guid, Receipt>();
var counter = 0;

app.MapGet("/", () =>
{
    var rows = string.Join("", received.Values.OrderByDescending(r => r.ReceivedAt).Select(r =>
        $"<tr><td>{r.ReceiptNumber}</td><td>{r.ReceivedAt.ToLocalTime():dd.MM.yyyy HH:mm:ss}</td>" +
        $"<td>{WebUtility.HtmlEncode(r.RegistrationNumber)}</td><td>{WebUtility.HtmlEncode(r.Result)}</td>" +
        $"<td><code>{r.CorrelationId}</code></td></tr>"));
    string Button(double v, string text) =>
        $"<form method='post' action='/admin/failure-rate?value={v.ToString(System.Globalization.CultureInfo.InvariantCulture)}' style='display:inline'>" +
        $"<button{(Math.Abs(state.FailureRate - v) < 0.001 ? " disabled" : "")}>{text}</button></form> ";

    var html = $$"""
        <!doctype html><html lang="ru"><head><meta charset="utf-8"><title>FakePortal</title>
        <meta http-equiv="refresh" content="5">
        <style>body{font-family:system-ui,sans-serif;margin:24px;color:#222} table{border-collapse:collapse}
        td,th{border:1px solid #ccc;padding:4px 8px;font-size:14px} button{margin:2px}</style></head><body>
        <h1>FakePortal — имитация государственного Портала</h1>
        <p>Доля искусственных сбоев (HTTP 503): <b>{{state.FailureRate:P0}}</b><br>
        {{Button(0, "Без сбоев")}}{{Button(0.3, "30% сбоев")}}{{Button(1, "Портал «лежит» (100%)")}}</p>
        <h2>Принятые сообщения ({{received.Count}})</h2>
        <table><tr><th>Квитанция</th><th>Получено</th><th>Рег. номер</th><th>Результат</th><th>Correlation ID</th></tr>{{rows}}</table>
        </body></html>
        """;
    return Results.Content(html, "text/html; charset=utf-8");
});

app.MapPost("/admin/failure-rate", (double value) =>
{
    state.FailureRate = Math.Clamp(value, 0, 1);
    return Results.Redirect("/");
});

app.MapPost("/api/v1/messages/{type}", (string type, HttpRequest request, JsonElement payload) =>
{
    if (!Guid.TryParse(request.Headers["X-Correlation-Id"], out var correlationId))
        return Results.BadRequest(new { error = "Не передан заголовок X-Correlation-Id" });

    // Идемпотентность: повтор того же сообщения возвращает ту же квитанцию.
    if (received.TryGetValue(correlationId, out var existing))
        return Results.Ok(existing);

    if (Random.Shared.NextDouble() < state.FailureRate)
        return Results.Problem("Портал временно недоступен", statusCode: StatusCodes.Status503ServiceUnavailable);

    // Портал проверяет целостность: хеш переданного документа должен совпадать с заявленным.
    if (payload.TryGetProperty("content", out var content) && payload.TryGetProperty("contentSha256", out var sha))
    {
        var actual = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content.GetString() ?? "")));
        if (actual != sha.GetString())
            return Results.UnprocessableEntity(new { error = "Хеш документа не совпадает с contentSha256" });
    }

    var receipt = new Receipt(
        $"PRT-{DateTime.UtcNow:yyyy}-{Interlocked.Increment(ref counter):D6}",
        correlationId, type, DateTime.UtcNow,
        payload.TryGetProperty("registrationNumber", out var rn) ? rn.GetString() ?? "" : "",
        payload.TryGetProperty("result", out var res) ? res.GetString() ?? "" : "");
    received[correlationId] = receipt;
    return Results.Ok(receipt);
});

app.MapGet("/api/v1/messages", () => received.Values.OrderBy(r => r.ReceivedAt));

app.Run();

record Receipt(string ReceiptNumber, Guid CorrelationId, string Type, DateTime ReceivedAt,
    string RegistrationNumber, string Result);

class PortalState
{
    private double _failureRate;
    public double FailureRate { get => Volatile.Read(ref _failureRate); set => Volatile.Write(ref _failureRate, value); }
}
