using Expertise.Domain.Cases;
using Expertise.Domain.Common;
using Expertise.Domain.Conclusions;
using Expertise.Domain.Integration;
using Expertise.Domain.Organizations;
using Expertise.Domain.Projects;
using Expertise.Domain.Remarks;
using Expertise.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Expertise.Infrastructure.Reports;

/// <summary>Отчётный период. Пустые границы — без ограничения.</summary>
public record ReportPeriod(DateOnly? From, DateOnly? To)
{
    public static readonly ReportPeriod All = new(null, null);

    public bool Contains(DateTime utc)
    {
        var d = DateOnly.FromDateTime(utc.ToLocalTime());
        return (From is null || d >= From) && (To is null || d <= To);
    }

    public string Describe() => (From, To) switch
    {
        (null, null) => "за всё время",
        ({ } f, null) => $"с {f:dd.MM.yyyy}",
        (null, { } t) => $"по {t:dd.MM.yyyy}",
        ({ } f, { } t) => $"с {f:dd.MM.yyyy} по {t:dd.MM.yyyy}"
    };
}

// ---------- Отчёты экспертной организации ----------

/// <param name="DaysLate">Сколько дней просрочено; отрицательное — сколько дней осталось.</param>
public record DeadlineItem(string Kind, Guid CaseId, string RegistrationNumber, string What,
    string Responsible, DateOnly DueDate, int DaysLate);

public record ExpertWorkload(Guid UserId, string Name, int ActiveSections, int ClosedSections,
    int OverdueSections, int RemarksIssued, int OpenRemarks, int CriticalRemarks);

public record StatusReport(
    IReadOnlyDictionary<CaseStatus, int> CasesByStatus,
    IReadOnlyDictionary<ProjectStatus, int> ProjectsByStatus,
    int CasesTotal,
    int SignedTotal,
    double? AverageDaysToSign,
    int SignedOnTime,
    int SignedLate,
    IReadOnlyDictionary<ConclusionResult, int> Results,
    IReadOnlyDictionary<RemarkCategory, int> RemarksByCategory);

public record FailureItem(DateTime At, string Source, string? RegistrationNumber, string Error);

public record FailureReport(int PortalPending, int PortalDelivered, int PortalFailed, int FailedAttempts,
    double? AverageAttemptsToDeliver, IReadOnlyList<FailureItem> Items);

public record OrganizationReport(
    DateOnly Today,
    ReportPeriod Period,
    IReadOnlyList<DeadlineItem> Overdue,
    IReadOnlyList<DeadlineItem> DueSoon,
    IReadOnlyList<ExpertWorkload> Workload,
    StatusReport Statuses,
    FailureReport Failures);

// ---------- Обезличенная аналитика Палаты ----------

public record ChamberOrganizationRow(
    string Organization, int Cases, int Active, int Signed, int Overdue,
    double? AverageDaysToSign, int Positive, int Negative,
    int Experts, double? ActiveSectionsPerExpert, double? RemarksPerCase, int PortalFailures);

public record ChamberMonth(string Month, int Accepted, int Signed);

public record ChamberReport(
    ReportPeriod Period,
    int Organizations,
    int CasesTotal,
    IReadOnlyDictionary<CaseStatus, int> CasesByStatus,
    double? AverageDaysToSign,
    double? OnTimeShare,
    IReadOnlyDictionary<ConclusionResult, int> Results,
    IReadOnlyDictionary<RemarkCategory, int> RemarksByCategory,
    IReadOnlyList<ChamberOrganizationRow> ByOrganization,
    IReadOnlyList<ChamberMonth> ByMonth);

/// <summary>
/// Отчёты п. 5.6 ТЗ. Отчёты организации строятся через обычные запросы — их ограничивают
/// фильтры изоляции. Аналитика Палаты собирает данные всех организаций, поэтому возвращает
/// только числа: без проектов, адресов, заказчиков и ФИО.
/// </summary>
public class ReportService(AppDbContext db, ICurrentUser currentUser, TimeProvider clock)
{
    public const int DueSoonDays = 7;

    private DateOnly Today => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);

    private Guid OrgId => currentUser.OrganizationId
        ?? throw new DomainException("Отчёты доступны только сотрудникам организации.");

    public async Task<OrganizationReport> BuildAsync(ReportPeriod period, CancellationToken ct = default)
    {
        var org = OrgId;
        var cases = await db.ExpertCases
            .Where(c => c.ExpertOrganizationId == org)
            .Include(c => c.Project).ThenInclude(p => p!.CustomerOrganization)
            .Include(c => c.Sections)
            .Include(c => c.Remarks)
            .Include(c => c.Conclusions)
            .AsSplitQuery()
            .AsNoTracking()
            .ToListAsync(ct);

        var experts = await ExpertsOfAsync(org, ct);
        var userIds = cases.SelectMany(c => c.Sections.Select(s => s.ExpertUserId))
            .Concat(cases.Select(c => c.GroupLeadUserId))
            .OfType<Guid>().Distinct().ToList();
        var names = await db.Users.Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
        foreach (var e in experts) names.TryAdd(e.Key, e.Value);

        var (overdue, dueSoon) = Deadlines(cases, names);

        return new OrganizationReport(
            Today, period, overdue, dueSoon,
            Workload(cases, experts),
            await StatusesAsync(cases, org, period, ct),
            await FailuresAsync(period, ct));
    }

    private (List<DeadlineItem> Overdue, List<DeadlineItem> DueSoon) Deadlines(
        List<ExpertCase> cases, Dictionary<Guid, string> names)
    {
        var today = Today;
        string Name(Guid? id) => id is { } x && names.TryGetValue(x, out var n) ? n : "не назначен";
        var items = new List<DeadlineItem>();

        foreach (var c in cases)
        {
            var reg = c.Project!.RegistrationNumber;
            if (c.DueDate is { } caseDue && c.Status < CaseStatus.Signed)
                items.Add(new DeadlineItem("Дело", c.Id, reg, $"Экспертиза: {Display(c.Status)}",
                    $"Рук. группы: {Name(c.GroupLeadUserId)}", caseDue, today.DayNumber - caseDue.DayNumber));

            if (c.Status is CaseStatus.TeamForming or CaseStatus.InReview)
                foreach (var s in c.Sections.Where(s => s.DueDate is not null && s.Status != SectionStatus.Closed))
                    items.Add(new DeadlineItem("Раздел", c.Id, reg, $"{s.Code} — {s.Name}",
                        Name(s.ExpertUserId), s.DueDate!.Value, today.DayNumber - s.DueDate!.Value.DayNumber));

            // Ответ на замечание — срок заказчика: экспертной организации важно видеть, кто задерживает.
            foreach (var r in c.Remarks.Where(r => r.ResponseDueDate is not null &&
                                                   r.Status is RemarkStatus.Sent or RemarkStatus.Rejected))
                items.Add(new DeadlineItem("Ответ на замечание", c.Id, reg,
                    Shorten(r.Text, 80), $"Заказчик: {c.Project.CustomerOrganization?.Name}",
                    r.ResponseDueDate!.Value, today.DayNumber - r.ResponseDueDate!.Value.DayNumber));
        }

        return (
            items.Where(i => i.DaysLate > 0).OrderByDescending(i => i.DaysLate).ToList(),
            items.Where(i => i.DaysLate <= 0 && -i.DaysLate <= DueSoonDays).OrderBy(i => i.DueDate).ToList());
    }

    private List<ExpertWorkload> Workload(List<ExpertCase> cases, Dictionary<Guid, string> experts)
    {
        var today = Today;
        var sections = cases.SelectMany(c => c.Sections.Select(s => (Case: c, Section: s))).ToList();
        var remarks = cases.SelectMany(c => c.Remarks).ToList();

        // В отчёт попадают все эксперты организации — в том числе те, у кого сейчас нет работы.
        var ids = experts.Keys
            .Concat(sections.Select(x => x.Section.ExpertUserId).OfType<Guid>())
            .Distinct();

        return ids.Select(id =>
        {
            var mine = sections.Where(x => x.Section.ExpertUserId == id).ToList();
            var active = mine.Where(x => x.Section.Status != SectionStatus.Closed && x.Case.Status < CaseStatus.Signed).ToList();
            var issued = remarks.Where(r => r.AuthorUserId == id && !r.IsDraft).ToList();
            return new ExpertWorkload(
                id,
                experts.GetValueOrDefault(id, "Сотрудник другой роли"),
                active.Count,
                mine.Count(x => x.Section.Status == SectionStatus.Closed),
                active.Count(x => x.Section.DueDate < today),
                issued.Count,
                issued.Count(r => r.Status != RemarkStatus.Closed),
                issued.Count(r => r.Category == RemarkCategory.Critical));
        })
        .OrderByDescending(w => w.ActiveSections).ThenBy(w => w.Name)
        .ToList();
    }

    private async Task<StatusReport> StatusesAsync(List<ExpertCase> allCases, Guid org, ReportPeriod period,
        CancellationToken ct)
    {
        var cases = allCases.Where(c => period.Contains(c.CreatedAt)).ToList();
        var projects = await db.Projects
            .Where(p => p.ExpertOrganizationId == org)
            .Select(p => new { p.Status, p.CreatedAt })
            .ToListAsync(ct);

        var signed = cases.Select(c => (Case: c, SignedAt: FirstSignedAt(c))).Where(x => x.SignedAt is not null).ToList();
        var results = cases.Select(c => c.Conclusions.LastOrDefault(k => k.Status == ConclusionStatus.Signed))
            .OfType<Conclusion>().ToList();

        return new StatusReport(
            CountBy(cases, c => c.Status),
            CountBy(projects.Where(p => period.Contains(p.CreatedAt)), p => p.Status),
            cases.Count,
            signed.Count,
            signed.Count == 0 ? null : Math.Round(signed.Average(x => (x.SignedAt!.Value - x.Case.CreatedAt).TotalDays), 1),
            signed.Count(x => x.Case.DueDate is null || DateOnly.FromDateTime(x.SignedAt!.Value) <= x.Case.DueDate),
            signed.Count(x => x.Case.DueDate is { } due && DateOnly.FromDateTime(x.SignedAt!.Value) > due),
            CountBy(results, k => k.Result),
            CountBy(cases.SelectMany(c => c.Remarks).Where(r => !r.IsDraft), r => r.Category));
    }

    private async Task<FailureReport> FailuresAsync(ReportPeriod period, CancellationToken ct)
    {
        // PortalMessages и AuditEvents ограничены фильтром изоляции — видны только свои.
        var messages = await db.PortalMessages
            .Include(m => m.AttemptLog)
            .AsNoTracking()
            .ToListAsync(ct);
        var caseIds = messages.Select(m => m.ExpertCaseId).Distinct().ToList();
        var regNumbers = await db.ExpertCases.Where(c => caseIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Project!.RegistrationNumber })
            .ToDictionaryAsync(x => x.Id, x => x.RegistrationNumber, ct);

        var items = messages
            .SelectMany(m => m.AttemptLog.Where(a => !a.Success && period.Contains(a.RequestAt))
                .Select(a => new FailureItem(a.RequestAt, $"Портал, попытка {a.AttemptNumber}",
                    regNumbers.GetValueOrDefault(m.ExpertCaseId), a.Error ?? "")))
            .ToList();

        string[] actions = ["Conclusion.SignFailed", "Conclusion.VerifyFailed", "Portal.Failed", "Document.Rejected"];
        var events = await db.AuditEvents
            .Where(e => actions.Contains(e.Action))
            .OrderByDescending(e => e.Id)
            .Take(500)
            .AsNoTracking()
            .ToListAsync(ct);
        items.AddRange(events.Where(e => period.Contains(e.Timestamp)).Select(e => new FailureItem(
            e.Timestamp,
            e.Action switch
            {
                "Conclusion.SignFailed" => "Подписание",
                "Conclusion.VerifyFailed" => "Проверка подписи",
                "Portal.Failed" => "Портал: попытки исчерпаны",
                "Document.Rejected" => "Загрузка файла",
                _ => e.Action
            },
            null,
            e.Details ?? "")));

        var delivered = messages.Where(m => m.Status == PortalMessageStatus.Delivered).ToList();
        return new FailureReport(
            messages.Count(m => m.Status == PortalMessageStatus.Pending),
            delivered.Count,
            messages.Count(m => m.Status == PortalMessageStatus.Failed),
            messages.Sum(m => m.AttemptLog.Count(a => !a.Success && period.Contains(a.RequestAt))),
            delivered.Count == 0 ? null : Math.Round(delivered.Average(m => (double)m.Attempts), 1),
            items.OrderByDescending(i => i.At).Take(200).ToList());
    }

    // ---------- Палата ----------

    /// <summary>
    /// Аналитика по всем экспертным организациям для Палаты. Фильтр изоляции здесь отключён
    /// сознательно, поэтому метод сам проверяет, что запрос пришёл от сотрудника Палаты.
    /// </summary>
    public async Task<ChamberReport> BuildChamberAsync(ReportPeriod period, CancellationToken ct = default)
    {
        var org = OrgId;
        var isChamber = await db.Organizations.AnyAsync(o => o.Id == org && o.Type == OrganizationType.Chamber, ct);
        if (!isChamber || !currentUser.IsInRole(Roles.SystemAdmin))
            throw new DomainException("Аналитика по всем организациям доступна только Палате.");

        var today = Today;
        var organizations = await db.Organizations.IgnoreQueryFilters()
            .Where(o => o.Type == OrganizationType.ExpertOrganization)
            .OrderBy(o => o.Name)
            .AsNoTracking()
            .ToListAsync(ct);

        // Загружаем только то, что нужно для подсчётов: без текстов, файлов и реквизитов заказчика.
        var cases = (await db.ExpertCases.IgnoreQueryFilters()
                .Include(c => c.Sections)
                .Include(c => c.Remarks)
                .Include(c => c.Conclusions)
                .AsSplitQuery()
                .AsNoTracking()
                .ToListAsync(ct))
            .Where(c => period.Contains(c.CreatedAt))
            .ToList();

        var expertsByOrg = await (
                from u in db.Users
                join ur in db.UserRoles on u.Id equals ur.UserId
                join r in db.Roles on ur.RoleId equals r.Id
                where r.Name == Roles.Expert
                select u.OrganizationId)
            .ToListAsync(ct);

        var failuresByOrg = await db.PortalAttempts.IgnoreQueryFilters()
            .Where(a => !a.Success)
            .Select(a => new { a.Message!.ExpertOrganizationId, a.RequestAt })
            .ToListAsync(ct);

        var rows = organizations.Select(o =>
        {
            var mine = cases.Where(c => c.ExpertOrganizationId == o.Id).ToList();
            var signed = mine.Select(FirstSignedAt).Zip(mine).Where(x => x.First is not null).ToList();
            var results = mine.Select(c => c.Conclusions.LastOrDefault(k => k.Status == ConclusionStatus.Signed))
                .OfType<Conclusion>().ToList();
            var experts = expertsByOrg.Count(id => id == o.Id);
            var activeSections = mine.Where(c => c.Status < CaseStatus.Signed)
                .SelectMany(c => c.Sections).Count(s => s.ExpertUserId is not null && s.Status != SectionStatus.Closed);

            return new ChamberOrganizationRow(
                o.Name,
                mine.Count,
                mine.Count(c => c.Status < CaseStatus.Signed),
                signed.Count,
                mine.Count(c => c.Status < CaseStatus.Signed && c.DueDate < today),
                signed.Count == 0 ? null : Math.Round(signed.Average(x => (x.First!.Value - x.Second.CreatedAt).TotalDays), 1),
                results.Count(k => k.Result == ConclusionResult.Positive),
                results.Count(k => k.Result == ConclusionResult.Negative),
                experts,
                experts == 0 ? null : Math.Round((double)activeSections / experts, 1),
                mine.Count == 0 ? null : Math.Round((double)mine.Sum(c => c.Remarks.Count(r => !r.IsDraft)) / mine.Count, 1),
                failuresByOrg.Count(f => f.ExpertOrganizationId == o.Id && period.Contains(f.RequestAt)));
        }).ToList();

        var allSigned = cases.Select(c => (Case: c, SignedAt: FirstSignedAt(c))).Where(x => x.SignedAt is not null).ToList();
        var withDue = allSigned.Where(x => x.Case.DueDate is not null).ToList();

        var months = cases.Select(c => Month(c.CreatedAt))
            .Concat(allSigned.Select(x => Month(x.SignedAt!.Value)))
            .Distinct().Order()
            .Select(m => new ChamberMonth(m,
                cases.Count(c => Month(c.CreatedAt) == m),
                allSigned.Count(x => Month(x.SignedAt!.Value) == m)))
            .ToList();

        return new ChamberReport(
            period,
            organizations.Count,
            cases.Count,
            CountBy(cases, c => c.Status),
            allSigned.Count == 0 ? null : Math.Round(allSigned.Average(x => (x.SignedAt!.Value - x.Case.CreatedAt).TotalDays), 1),
            withDue.Count == 0 ? null : (double)withDue.Count(x => DateOnly.FromDateTime(x.SignedAt!.Value) <= x.Case.DueDate) / withDue.Count,
            CountBy(cases.Select(c => c.Conclusions.LastOrDefault(k => k.Status == ConclusionStatus.Signed)).OfType<Conclusion>(), k => k.Result),
            CountBy(cases.SelectMany(c => c.Remarks).Where(r => !r.IsDraft), r => r.Category),
            rows,
            months);
    }

    // ---------- Вспомогательное ----------

    private async Task<Dictionary<Guid, string>> ExpertsOfAsync(Guid org, CancellationToken ct) =>
        await (from u in db.Users
               join ur in db.UserRoles on u.Id equals ur.UserId
               join r in db.Roles on ur.RoleId equals r.Id
               where r.Name == Roles.Expert && u.OrganizationId == org
               select new { u.Id, u.FullName })
            .ToDictionaryAsync(x => x.Id, x => x.FullName, ct);

    /// <summary>Когда дело впервые получило подписанное заключение (исправленные версии не сдвигают дату).</summary>
    private static DateTime? FirstSignedAt(ExpertCase c) =>
        c.Conclusions.Where(k => k.SignedAt is not null).Select(k => k.SignedAt).Min();

    private static string Month(DateTime utc) => utc.ToLocalTime().ToString("yyyy-MM");

    private static Dictionary<TKey, int> CountBy<T, TKey>(IEnumerable<T> items, Func<T, TKey> key)
        where TKey : notnull =>
        items.GroupBy(key).ToDictionary(g => g.Key, g => g.Count());

    private static string Display(Enum value) =>
        value.GetType().GetField(value.ToString())?
            .GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.DisplayAttribute), false)
            .Cast<System.ComponentModel.DataAnnotations.DisplayAttribute>()
            .FirstOrDefault()?.Name ?? value.ToString();

    private static string Shorten(string text, int max) =>
        text.Length <= max ? text : text[..(max - 1)] + "…";
}
