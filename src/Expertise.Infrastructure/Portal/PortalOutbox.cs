using System.Text.Encodings.Web;
using System.Text.Json;
using Expertise.Domain.Cases;
using Expertise.Domain.Common;
using Expertise.Domain.Conclusions;
using Expertise.Domain.Integration;
using Expertise.Infrastructure.Audit;
using Expertise.Infrastructure.Notifications;
using Expertise.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Expertise.Infrastructure.Portal;

public class PortalOptions
{
    public string BaseUrl { get; set; } = "http://localhost:5300/";

    /// <summary>Как часто фоновый обработчик проверяет очередь.</summary>
    public int PollSeconds { get; set; } = 3;

    /// <summary>Сколько попыток в одной серии, прежде чем сообщение получит статус «Ошибка».</summary>
    public int MaxAttempts { get; set; } = 6;

    /// <summary>Пауза после первой неудачи; дальше удваивается (5, 10, 20, 40 с…).</summary>
    public int BaseDelaySeconds { get; set; } = 5;
}

public static class PortalPayload
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// Сообщение «результат экспертизы». Состав полей условный: официальной спецификации
    /// Портала нет (п. 13 ТЗ). Передаём подписанный документ целиком, чтобы Портал мог проверить подписи.
    /// </summary>
    public static string ForConclusion(ExpertCase c, Conclusion k) => JsonSerializer.Serialize(new
    {
        registrationNumber = c.Project!.RegistrationNumber,
        projectId = c.ProjectId,
        objectName = c.Project.Name,
        customerBin = c.Project.CustomerOrganization?.Bin,
        expertOrganizationBin = c.Project.ExpertOrganization?.Bin,
        result = k.Result.ToString(),
        conclusionVersion = k.VersionNumber,
        signedAtUtc = k.SignedAt,
        contentSha256 = k.ContentSha256,
        content = k.ContentSnapshot,
        signatures = k.Signatures.OrderBy(s => s.SignedAt).Select(s => new
        {
            signer = s.SignerName,
            role = s.SignerRole,
            keyThumbprint = s.KeyThumbprint,
            publicKeyPem = s.PublicKeyPem,
            signatureBase64 = s.SignatureBase64
        })
    }, Json);
}

/// <summary>
/// Обработка очереди исходящих сообщений. Вынесена из фонового сервиса отдельно,
/// чтобы её можно было вызвать из теста без таймеров.
/// </summary>
public class PortalOutboxProcessor(
    AppDbContext db,
    IPortalGateway gateway,
    IAuditService audit,
    Notifier notify,
    IOptions<PortalOptions> options,
    TimeProvider clock,
    ILogger<PortalOutboxProcessor> logger)
{
    private static readonly AuditActor SystemActor = new(null, null, "Система (обмен с Порталом)");

    /// <summary>Отправить все сообщения, у которых наступило время попытки. Возвращает число обработанных.</summary>
    public async Task<int> ProcessDueAsync(CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var opt = options.Value;

        // Фоновый процесс работает без пользователя, поэтому фильтр изоляции отключён явно.
        var due = await db.PortalMessages.IgnoreQueryFilters()
            .Where(m => m.Status == PortalMessageStatus.Pending && m.NextAttemptAt <= now)
            .OrderBy(m => m.NextAttemptAt)
            .Take(20)
            .ToListAsync(ct);

        foreach (var message in due)
        {
            var requestAt = clock.GetUtcNow().UtcDateTime;
            var result = await gateway.SendAsync(message.CorrelationId, message.MessageType, message.PayloadJson, ct);
            var responseAt = clock.GetUtcNow().UtcDateTime;
            var actor = SystemActor with { OrganizationId = message.ExpertOrganizationId };

            if (result.Success)
            {
                message.RecordSuccess(result.ReceiptNumber, requestAt, responseAt);
                var expertCase = await db.ExpertCases.IgnoreQueryFilters()
                    .Include(c => c.Conclusions)
                    .Include(c => c.Project)
                    .FirstAsync(c => c.Id == message.ExpertCaseId, ct);
                if (expertCase.Status == CaseStatus.Signed)
                    expertCase.MarkSentToPortal();

                var reg = expertCase.Project!.RegistrationNumber;
                notify.ToUser(expertCase.GroupLeadUserId, $"Портал принял заключение по делу {reg}",
                    $"Квитанция {result.ReceiptNumber}. Дело можно закрыть.", Notifier.CaseLink(expertCase.Id, "portal"));
                await notify.ToRolesAsync(expertCase.CustomerOrganizationId, [Roles.Customer],
                    $"Заключение по проекту {reg} передано в государственный Портал",
                    $"Квитанция Портала {result.ReceiptNumber}.", Notifier.CaseLink(expertCase.Id, "conclusion"), ct);

                logger.LogInformation("Портал принял сообщение {CorrelationId}, квитанция {Receipt}",
                    message.CorrelationId, result.ReceiptNumber);
                await audit.RecordAsync("Portal.Delivered", nameof(PortalMessage), message.Id.ToString(),
                    $"квитанция {result.ReceiptNumber}; попытка {message.Attempts}", actor, ct);
            }
            else
            {
                message.RecordFailure(result.Error ?? "Неизвестная ошибка", requestAt, responseAt,
                    TimeSpan.FromSeconds(opt.BaseDelaySeconds));

                if (message.Status == PortalMessageStatus.Failed)
                {
                    var info = await db.ExpertCases.IgnoreQueryFilters()
                        .Where(c => c.Id == message.ExpertCaseId)
                        .Select(c => new { c.GroupLeadUserId, c.Project!.RegistrationNumber })
                        .FirstAsync(ct);
                    var title = $"Не удалось передать заключение {info.RegistrationNumber} в Портал";
                    var text = $"Попыток: {message.Attempts}. Ошибка: {result.Error}. Повторите отправку вручную.";
                    notify.ToUser(info.GroupLeadUserId, title, text, Notifier.CaseLink(message.ExpertCaseId, "portal"));
                    await notify.ToRolesAsync(message.ExpertOrganizationId, [Roles.OrgAdmin], title, text,
                        Notifier.CaseLink(message.ExpertCaseId, "portal"), ct);
                }

                logger.LogWarning("Сбой отправки {CorrelationId} (попытка {Attempt}): {Error}",
                    message.CorrelationId, message.Attempts, result.Error);
                await audit.RecordAsync(
                    message.Status == PortalMessageStatus.Failed ? "Portal.Failed" : "Portal.AttemptFailed",
                    nameof(PortalMessage), message.Id.ToString(),
                    $"попытка {message.Attempts}: {result.Error}", actor, ct);
            }
        }

        return due.Count;
    }
}

/// <summary>Фоновый сервис: раз в несколько секунд разбирает очередь сообщений в Портал.</summary>
public class PortalOutboxWorker(IServiceScopeFactory scopes, IOptions<PortalOptions> options,
    ILogger<PortalOutboxWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, options.Value.PollSeconds)));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<PortalOutboxProcessor>().ProcessDueAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Ошибка обработчика не должна останавливать приложение — попробуем на следующем такте.
                logger.LogError(ex, "Ошибка обработки очереди Портала");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
