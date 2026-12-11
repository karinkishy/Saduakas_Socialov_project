using Expertise.Domain.Common;
using Expertise.Infrastructure.Audit;
using Expertise.Infrastructure.Reports;
using Expertise.Web.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Expertise.Web.Controllers;

/// <summary>Отчёты экспертной организации (п. 5.6 ТЗ): сроки, нагрузка, статусы, сбои.</summary>
[Authorize(Roles = $"{Roles.OrgAdmin},{Roles.GroupLead},{Roles.Auditor}")]
public class ReportsController(ReportService reports, IAuditService audit, TimeProvider clock) : Controller
{
    public async Task<IActionResult> Index(DateOnly? from, DateOnly? to)
    {
        var period = ReportPeriods.Normalize(from, to, this);
        return View(await reports.BuildAsync(period));
    }

    /// <summary>Выгрузка раздела отчёта в CSV. Каждая выгрузка фиксируется в журнале аудита.</summary>
    public async Task<IActionResult> Export(string kind, DateOnly? from, DateOnly? to)
    {
        var period = ReportPeriods.Normalize(from, to, this);
        var r = await reports.BuildAsync(period);

        byte[]? csv = kind switch
        {
            "deadlines" => Csv.Build(
                ["Состояние", "Тип", "Рег. номер", "Что", "Ответственный", "Срок", "Дней просрочки / осталось"],
                r.Overdue.Select(i => Row("Просрочено", i, i.DaysLate))
                    .Concat(r.DueSoon.Select(i => Row("Срок близко", i, -i.DaysLate)))),
            "workload" => Csv.Build(
                ["Эксперт", "Разделов в работе", "Закрыто разделов", "Просрочено разделов",
                 "Выдано замечаний", "Открытых замечаний", "Критических"],
                r.Workload.Select(w => new object?[]
                    { w.Name, w.ActiveSections, w.ClosedSections, w.OverdueSections, w.RemarksIssued, w.OpenRemarks, w.CriticalRemarks })),
            "statuses" => Csv.Build(["Показатель", "Значение"], StatusRows(r.Statuses)),
            "failures" => Csv.Build(
                ["Время", "Источник", "Рег. номер", "Ошибка"],
                r.Failures.Items.Select(i => new object?[] { i.At, i.Source, i.RegistrationNumber, i.Error })),
            _ => null
        };
        if (csv is null)
            return NotFound();

        await audit.RecordAsync("Report.Export", "Report", kind, period.Describe());
        return File(csv, "text/csv; charset=utf-8", $"report-{kind}-{clock.GetLocalNow():yyyy-MM-dd}.csv");
    }

    private static object?[] Row(string state, DeadlineItem i, int days) =>
        [state, i.Kind, i.RegistrationNumber, i.What, i.Responsible, i.DueDate, days];

    private static IEnumerable<object?[]> StatusRows(StatusReport s)
    {
        yield return ["Дел за период", s.CasesTotal];
        foreach (var (status, n) in s.CasesByStatus.OrderBy(x => x.Key))
            yield return [$"Дела: {status.DisplayName()}", n];
        foreach (var (status, n) in s.ProjectsByStatus.OrderBy(x => x.Key))
            yield return [$"Проекты: {status.DisplayName()}", n];
        yield return ["Подписано заключений", s.SignedTotal];
        yield return ["Средний срок до подписания, дней", s.AverageDaysToSign];
        yield return ["Подписано в срок", s.SignedOnTime];
        yield return ["Подписано с опозданием", s.SignedLate];
        foreach (var (result, n) in s.Results)
            yield return [$"Результат: {result.DisplayName()}", n];
        foreach (var (category, n) in s.RemarksByCategory.OrderBy(x => x.Key))
            yield return [$"Замечания: {category.DisplayName()}", n];
    }
}

/// <summary>Обезличенная аналитика для Палаты по всем экспертным организациям.</summary>
[Authorize(Roles = Roles.SystemAdmin)]
public class ChamberController(ReportService reports, IAuditService audit, TimeProvider clock) : Controller
{
    public async Task<IActionResult> Index(DateOnly? from, DateOnly? to)
    {
        var period = ReportPeriods.Normalize(from, to, this);
        try
        {
            var report = await reports.BuildChamberAsync(period);
            await audit.RecordAsync("Report.ChamberView", "Report", "chamber", period.Describe());
            return View(report);
        }
        catch (DomainException)
        {
            return Forbid();
        }
    }

    public async Task<IActionResult> Export(DateOnly? from, DateOnly? to)
    {
        var period = ReportPeriods.Normalize(from, to, this);
        ChamberReport r;
        try
        {
            r = await reports.BuildChamberAsync(period);
        }
        catch (DomainException)
        {
            return Forbid();
        }

        var csv = Csv.Build(
            ["Организация", "Дел", "В работе", "Подписано", "Просрочено", "Средний срок, дней",
             "Положительных", "Отрицательных", "Экспертов", "Разделов на эксперта", "Замечаний на дело", "Сбоев обмена с Порталом"],
            r.ByOrganization.Select(o => new object?[]
            {
                o.Organization, o.Cases, o.Active, o.Signed, o.Overdue, o.AverageDaysToSign,
                o.Positive, o.Negative, o.Experts, o.ActiveSectionsPerExpert, o.RemarksPerCase, o.PortalFailures
            }));

        await audit.RecordAsync("Report.Export", "Report", "chamber", period.Describe());
        return File(csv, "text/csv; charset=utf-8", $"chamber-analytics-{clock.GetLocalNow():yyyy-MM-dd}.csv");
    }
}

internal static class ReportPeriods
{
    /// <summary>Если границы перепутаны — меняем местами и сообщаем пользователю.</summary>
    public static ReportPeriod Normalize(DateOnly? from, DateOnly? to, Controller c)
    {
        if (from > to)
        {
            (from, to) = (to, from);
            c.ViewData["PeriodWarning"] = "Начало периода было позже конца — даты поменяны местами.";
        }
        return new ReportPeriod(from, to);
    }
}
