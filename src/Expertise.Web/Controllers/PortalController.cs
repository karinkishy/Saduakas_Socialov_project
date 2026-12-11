using Expertise.Domain.Cases;
using Expertise.Domain.Common;
using Expertise.Domain.Conclusions;
using Expertise.Domain.Integration;
using Expertise.Infrastructure.Audit;
using Expertise.Infrastructure.Notifications;
using Expertise.Infrastructure.Persistence;
using Expertise.Infrastructure.Portal;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Expertise.Web.Controllers;

/// <summary>
/// Передача результата экспертизы в госПортал (п. 5.5 ТЗ).
/// Контроллер только ставит сообщение в очередь — отправляет его фоновый PortalOutboxWorker.
/// </summary>
[Authorize(Roles = $"{Roles.GroupLead},{Roles.OrgAdmin}")]
public class PortalController(
    AppDbContext db,
    ICurrentUser currentUser,
    IAuditService audit,
    IOptions<PortalOptions> options,
    Notifier notify,
    TimeProvider clock) : Controller
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Send(Guid caseId)
    {
        var c = await db.LoadCaseAsync(caseId);
        if (c is null)
            return NotFound();
        if (c.ExpertOrganizationId != currentUser.OrganizationId)
            return Forbid();

        var conclusion = c.CurrentConclusion;
        if (c.Status != CaseStatus.Signed || conclusion?.Status != ConclusionStatus.Signed)
            return Fail(caseId, "Отправить в Портал можно только подписанное заключение.");

        var alreadyQueued = await db.PortalMessages.AnyAsync(m =>
            m.ConclusionId == conclusion.Id && m.Status != PortalMessageStatus.Failed);
        if (alreadyQueued)
            return Fail(caseId, "Это заключение уже в очереди или доставлено.");

        var message = new PortalMessage
        {
            ExpertCaseId = c.Id,
            ConclusionId = conclusion.Id,
            MessageType = PortalMessage.ConclusionType,
            PayloadJson = PortalPayload.ForConclusion(c, conclusion),
            CreatedAt = Now,
            ExpertOrganizationId = c.ExpertOrganizationId,
            CustomerOrganizationId = c.CustomerOrganizationId
        };
        message.ScheduleFirstAttempt(Now, options.Value.MaxAttempts);
        db.PortalMessages.Add(message);

        // Сообщение и запись аудита сохраняются одной транзакцией (Transactional Outbox).
        await audit.RecordAsync("Portal.Enqueue", nameof(PortalMessage), message.Id.ToString(),
            $"заключение v{conclusion.VersionNumber}; correlationId={message.CorrelationId}");

        TempData["Success"] = "Заключение поставлено в очередь на отправку в Портал. Статус обновится автоматически.";
        return Back(caseId);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Retry(Guid messageId)
    {
        var message = await db.PortalMessages.FirstOrDefaultAsync(m => m.Id == messageId);
        if (message is null)
            return NotFound();
        if (message.ExpertOrganizationId != currentUser.OrganizationId)
            return Forbid();

        try
        {
            message.Retry(Now, options.Value.MaxAttempts);
        }
        catch (DomainException ex)
        {
            return Fail(message.ExpertCaseId, ex.Message);
        }

        await audit.RecordAsync("Portal.Retry", nameof(PortalMessage), message.Id.ToString(),
            $"ручной повтор после {message.Attempts} попыток");
        TempData["Success"] = "Отправка возобновлена.";
        return Back(message.ExpertCaseId);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CloseCase(Guid caseId)
    {
        var c = await db.LoadCaseAsync(caseId);
        if (c is null)
            return NotFound();
        if (c.ExpertOrganizationId != currentUser.OrganizationId)
            return Forbid();

        try
        {
            c.Close();
        }
        catch (DomainException ex)
        {
            return Fail(caseId, ex.Message);
        }

        await notify.ToRolesAsync(c.CustomerOrganizationId, [Roles.Customer],
            $"Экспертиза по проекту {c.Project!.RegistrationNumber} завершена, дело закрыто",
            null, Notifier.CaseLink(c.Id, "conclusion"));
        await audit.RecordAsync("Case.Close", nameof(ExpertCase), c.Id.ToString());
        TempData["Success"] = "Экспертное дело закрыто.";
        return Back(caseId);
    }

    private IActionResult Fail(Guid caseId, string message)
    {
        TempData["Error"] = message;
        return Back(caseId);
    }

    private IActionResult Back(Guid caseId) => RedirectToAction("Details", "Cases", new { id = caseId }, "portal");
}
