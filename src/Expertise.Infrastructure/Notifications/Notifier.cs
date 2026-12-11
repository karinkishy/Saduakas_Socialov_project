using Expertise.Domain.Cases;
using Expertise.Domain.Common;
using Expertise.Domain.Notifications;
using Expertise.Domain.Remarks;
using Expertise.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Expertise.Infrastructure.Notifications;

/// <summary>
/// Создаёт уведомления. Метод только добавляет записи в контекст — сохраняются они вместе
/// с бизнес-изменением и записью аудита, одной транзакцией. Автору действия уведомление не приходит.
/// </summary>
public class Notifier(AppDbContext db, ICurrentUser currentUser, TimeProvider clock)
{
    public void ToUsers(IEnumerable<Guid?> userIds, string title, string? text = null, string? link = null)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var id in userIds.OfType<Guid>().Distinct().Where(id => id != currentUser.UserId))
            db.Notifications.Add(new Notification { UserId = id, Title = title, Text = text, Link = link, CreatedAt = now });
    }

    public void ToUser(Guid? userId, string title, string? text = null, string? link = null) =>
        ToUsers([userId], title, text, link);

    /// <summary>Всем сотрудникам организации с любой из указанных ролей (заблокированным — нет).</summary>
    public async Task ToRolesAsync(Guid organizationId, string[] roles, string title, string? text = null,
        string? link = null, CancellationToken ct = default)
    {
        ToUsers((await UsersInRolesAsync(organizationId, roles, ct)).Select(id => (Guid?)id), title, text, link);
    }

    public async Task<List<Guid>> UsersInRolesAsync(Guid organizationId, string[] roles, CancellationToken ct = default)
    {
        // Заблокированным администратором не пишем; временная блокировка (неверный пароль) не мешает.
        var blockedAfter = clock.GetUtcNow().AddYears(50);
        return await (from u in db.Users
                      join ur in db.UserRoles on u.Id equals ur.UserId
                      join r in db.Roles on ur.RoleId equals r.Id
                      where u.OrganizationId == organizationId && roles.Contains(r.Name!)
                            && (u.LockoutEnd == null || u.LockoutEnd < blockedAfter)
                      select u.Id)
            .Distinct()
            .ToListAsync(ct);
    }

    public static string CaseLink(Guid caseId, string? anchor = null) =>
        $"/Cases/Details/{caseId}" + (anchor is null ? "" : "#" + anchor);

    public static string ProjectLink(Guid projectId) => $"/Projects/Details/{projectId}";
}

/// <summary>
/// Напоминания о сроках: эксперту — о сроке раздела, заказчику — о сроке ответа на замечание.
/// Каждое напоминание («скоро срок» и «срок прошёл») приходит один раз — его ключ сохраняется.
/// </summary>
public class DeadlineReminderService(AppDbContext db, Notifier notifier, TimeProvider clock)
{
    public const int DaysBefore = 2;

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var horizon = today.AddDays(DaysBefore);
        var created = 0;

        // Фоновая задача работает без пользователя — фильтры изоляции отключены явно.
        var sections = await db.CaseSections.IgnoreQueryFilters()
            .Where(s => s.DueDate != null && s.DueDate <= horizon && s.ExpertUserId != null
                        && s.Status != SectionStatus.Closed
                        && s.ExpertCase!.Status <= CaseStatus.InReview)
            .Select(s => new { s.Id, s.Code, s.DueDate, s.ExpertUserId, s.ExpertCaseId, s.ExpertCase!.Project!.RegistrationNumber })
            .ToListAsync(ct);

        foreach (var s in sections)
        {
            var overdue = s.DueDate < today;
            created += await RemindOnceAsync(s.ExpertUserId!.Value,
                $"deadline:section:{s.Id}:{(overdue ? "overdue" : "soon")}:{s.DueDate:yyyyMMdd}",
                overdue
                    ? $"Просрочен срок раздела {s.Code} ({s.RegistrationNumber})"
                    : $"Срок раздела {s.Code} ({s.RegistrationNumber}) истекает {s.DueDate:dd.MM.yyyy}",
                "Закройте раздел или согласуйте новый срок с руководителем группы.",
                Notifier.CaseLink(s.ExpertCaseId), ct);
        }

        var remarks = await db.Remarks.IgnoreQueryFilters()
            .Where(r => r.ResponseDueDate != null && r.ResponseDueDate <= horizon
                        && (r.Status == RemarkStatus.Sent || r.Status == RemarkStatus.Rejected))
            .Select(r => new { r.Id, r.ResponseDueDate, r.ExpertCaseId, r.CustomerOrganizationId, r.ExpertCase!.Project!.RegistrationNumber })
            .ToListAsync(ct);

        foreach (var r in remarks)
        {
            var overdue = r.ResponseDueDate < today;
            foreach (var customer in await notifier.UsersInRolesAsync(r.CustomerOrganizationId, [Roles.Customer], ct))
                created += await RemindOnceAsync(customer,
                    $"deadline:remark:{r.Id}:{(overdue ? "overdue" : "soon")}:{r.ResponseDueDate:yyyyMMdd}",
                    overdue
                        ? $"Просрочен срок ответа на замечание ({r.RegistrationNumber})"
                        : $"Срок ответа на замечание ({r.RegistrationNumber}) — {r.ResponseDueDate:dd.MM.yyyy}",
                    null, Notifier.CaseLink(r.ExpertCaseId, $"remark-{r.Id}"), ct);
        }

        if (created > 0)
            await db.SaveChangesAsync(ct);
        return created;
    }

    private async Task<int> RemindOnceAsync(Guid userId, string key, string title, string? text, string link,
        CancellationToken ct)
    {
        var exists = await db.Notifications.IgnoreQueryFilters()
                         .AnyAsync(n => n.UserId == userId && n.DedupKey == key, ct)
                     || db.Notifications.Local.Any(n => n.UserId == userId && n.DedupKey == key);
        if (exists)
            return 0;

        db.Notifications.Add(new Notification
        {
            UserId = userId, Title = title, Text = text, Link = link, DedupKey = key,
            CreatedAt = clock.GetUtcNow().UtcDateTime
        });
        return 1;
    }
}

/// <summary>Раз в N минут проверяет сроки и рассылает напоминания.</summary>
public class DeadlineReminderWorker(IServiceScopeFactory scopes, ILogger<DeadlineReminderWorker> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var n = await scope.ServiceProvider.GetRequiredService<DeadlineReminderService>().RunAsync(stoppingToken);
                if (n > 0)
                    logger.LogInformation("Отправлено напоминаний о сроках: {Count}", n);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Ошибка рассылки напоминаний о сроках");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
