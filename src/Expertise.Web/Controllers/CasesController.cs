using Expertise.Domain.Cases;
using Expertise.Domain.Common;
using Expertise.Domain.Documents;
using Expertise.Domain.Remarks;
using Expertise.Infrastructure.Audit;
using Expertise.Infrastructure.Cases;
using Expertise.Infrastructure.Files;
using Expertise.Infrastructure.Identity;
using Expertise.Infrastructure.Notifications;
using Expertise.Infrastructure.Persistence;
using Expertise.Web.Models;
using Expertise.Web.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;

namespace Expertise.Web.Controllers;

/// <summary>
/// Экспертное дело: экспертная группа и назначения (п. 5.2 ТЗ),
/// замечания, ответы и повторная проверка (п. 5.3 ТЗ).
/// </summary>
public class CasesController(
    AppDbContext db,
    ICurrentUser currentUser,
    IAuditService audit,
    ConflictOfInterestChecker conflicts,
    UserManager<AppUser> userManager,
    IFileStorage storage,
    FileValidator validator,
    Notifier notify,
    TimeProvider clock) : Controller
{
    private const string Managers = $"{Roles.GroupLead},{Roles.OrgAdmin}";
    private const string ExpertSide = $"{Roles.Expert},{Roles.GroupLead},{Roles.OrgAdmin}";

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    // ================= Просмотр =================

    public async Task<IActionResult> Index()
    {
        var me = currentUser.UserId;
        var cases = await db.ExpertCases
            .Include(c => c.Project)
            .Include(c => c.Sections)
            .Include(c => c.Remarks)
            .Include(c => c.Conclusions)
            .AsSplitQuery()
            .AsNoTracking()
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync();

        var items = cases.Select(c => new CaseListItem(
            c.Id,
            c.Project!.RegistrationNumber,
            c.Project.Name,
            c.Status,
            c.DueDate,
            c.Sections.Count(s => s.Status == SectionStatus.Closed),
            c.Sections.Count,
            c.Sections.Count(s => s.ExpertUserId == me),
            c.Remarks.Count(r => r.Status == RemarkStatus.ResponseReceived),
            c.Remarks.Count(r => r.Status is RemarkStatus.Sent or RemarkStatus.Rejected),
            c.Conclusions.Any(k => k.Status == Expertise.Domain.Conclusions.ConclusionStatus.OnSigning))).ToList();

        return View(items);
    }

    public async Task<IActionResult> Details(Guid id)
    {
        var expertCase = await LoadCaseAsync(id);
        if (expertCase is null)
            return NotFound();

        await audit.RecordAsync("Case.View", nameof(ExpertCase), id.ToString());
        return View(await BuildViewModelAsync(expertCase));
    }

    // ================= Экспертная группа (п. 5.2) =================

    [Authorize(Roles = Roles.OrgAdmin)]
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> SetLead(Guid id, Guid leadUserId) => Execute(id, async c =>
    {
        if (!IsExpertOrgOf(c))
            return Outcome.Deny;
        if (!await IsOrgUserInRoleAsync(leadUserId, Roles.GroupLead))
            throw new DomainException("Выберите руководителя группы из своей организации.");

        c.GroupLeadUserId = leadUserId;
        notify.ToUser(leadUserId, $"Вы назначены руководителем экспертной группы ({c.Project!.RegistrationNumber})",
            c.Project.Name, Notifier.CaseLink(c.Id));
        return new Outcome("Case.SetLead", nameof(ExpertCase), c.Id.ToString(), $"lead={leadUserId}",
            "Руководитель экспертной группы назначен.");
    });

    [Authorize(Roles = Managers)]
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Assign(Guid id, Guid sectionId, Guid expertUserId, string? reason, DateOnly? dueDate) =>
        Execute(id, async c =>
        {
            if (!IsExpertOrgOf(c))
                return Outcome.Deny;
            var section = c.Sections.FirstOrDefault(s => s.Id == sectionId)
                          ?? throw new DomainException("Раздел не найден.");
            if (!await IsOrgUserInRoleAsync(expertUserId, Roles.Expert))
                throw new DomainException("Выберите эксперта из своей организации.");

            var conflict = await conflicts.CheckAsync(expertUserId, c.CustomerOrganizationId);
            if (conflict.IsBlocked)
                throw new DomainException($"Назначение запрещено — конфликт интересов: {string.Join("; ", conflict.Reasons)}.");

            section.AssignExpert(expertUserId, currentUser.UserId!.Value, reason ?? "", Now);
            section.DueDate = dueDate;
            notify.ToUser(expertUserId, $"Вы назначены на раздел {section.Code} ({c.Project!.RegistrationNumber})",
                (dueDate is { } due ? $"Срок: {due:dd.MM.yyyy}. " : "") + $"Основание: {reason}",
                Notifier.CaseLink(c.Id));

            var details = $"{section.Code} → {expertUserId}; основание: {reason}";
            var message = $"Эксперт назначен на раздел {section.Code}.";
            if (conflict.HasWarnings)
            {
                details += $"; ПРЕДУПРЕЖДЕНИЕ о конфликте интересов: {string.Join("; ", conflict.Reasons)}";
                message += $" Внимание: {string.Join("; ", conflict.Reasons)}.";
            }
            return new Outcome("Case.AssignExpert", nameof(CaseSection), section.Id.ToString(), details, message);
        });

    [Authorize(Roles = Managers)]
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> ChangeStatus(Guid id, CaseStatus to) => Execute(id, c =>
    {
        if (!IsExpertOrgOf(c))
            return Task.FromResult(Outcome.Deny);
        // Подписание и отправка в Портал — отдельные процедуры следующего этапа.
        if (to is not (CaseStatus.InReview or CaseStatus.ConclusionPreparation))
            throw new DomainException("Этот переход выполняется отдельной процедурой.");

        var from = c.Status;
        c.ChangeStatus(to);
        if (to == CaseStatus.InReview)
            notify.ToUsers(c.Sections.Select(s => s.ExpertUserId),
                $"Дело {c.Project!.RegistrationNumber} передано на рассмотрение", c.Project.Name, Notifier.CaseLink(c.Id));
        return Task.FromResult(new Outcome("Case.ChangeStatus", nameof(ExpertCase), c.Id.ToString(),
            $"{from} → {to}", $"Статус дела: {to.DisplayName()}."));
    });

    [Authorize(Roles = ExpertSide)]
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> CloseSection(Guid id, Guid sectionId) => Execute(id, c =>
    {
        var section = c.Sections.FirstOrDefault(s => s.Id == sectionId)
                      ?? throw new DomainException("Раздел не найден.");
        if (!CanWorkOn(c, section))
            return Task.FromResult(Outcome.Deny);

        c.CloseSection(section);
        if (c.Sections.All(s => s.Status == SectionStatus.Closed))
            notify.ToUser(c.GroupLeadUserId, $"Все разделы дела {c.Project!.RegistrationNumber} закрыты",
                "Можно переходить к подготовке заключения.", Notifier.CaseLink(c.Id, "conclusion"));
        return Task.FromResult(new Outcome("Section.Close", nameof(CaseSection), section.Id.ToString(),
            section.Code, $"Раздел {section.Code} закрыт."));
    });

    // ================= Замечания (п. 5.3) =================

    [Authorize(Roles = ExpertSide)]
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> AddRemark(Guid id, RemarkInput input) => Execute(id, c =>
    {
        var section = c.Sections.FirstOrDefault(s => s.Id == input.SectionId)
                      ?? throw new DomainException("Выберите раздел.");
        if (!CanWorkOn(c, section))
            return Task.FromResult(Outcome.Deny);
        if (input.FileVersionId is { } fv && !c.Project!.Documents.SelectMany(d => d.Versions).Any(v => v.Id == fv))
            throw new DomainException("Файл не относится к этому проекту.");

        var remark = c.AddRemark(section, currentUser.UserId!.Value, input.Text, input.Category, Now);
        remark.FileVersionId = input.FileVersionId;
        remark.PageRef = input.PageRef?.Trim();
        remark.NormativeReference = input.NormativeReference?.Trim();
        remark.ResponseDueDate = input.ResponseDueDate;

        return Task.FromResult(new Outcome("Remark.Create", nameof(Remark), remark.Id.ToString(),
            $"{section.Code}: {Short(remark.Text)}", "Замечание сохранено как черновик. Направьте его заказчику.")
        { Anchor = $"remark-{remark.Id}" });
    });

    [Authorize(Roles = ExpertSide)]
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> SendRemark(Guid remarkId) => OnRemark(remarkId, async (c, r) =>
    {
        if (!CanWorkOn(c, r.Section!))
            return Outcome.Deny;
        r.Send();
        await notify.ToRolesAsync(c.CustomerOrganizationId, [Roles.Customer],
            $"Новое замечание по разделу {r.Section!.Code} ({c.Project!.RegistrationNumber})",
            Short(r.Text) + (r.ResponseDueDate is { } due ? $" Ответить до {due:dd.MM.yyyy}." : ""),
            Notifier.CaseLink(c.Id, $"remark-{r.Id}"));
        return new Outcome("Remark.Send", nameof(Remark), r.Id.ToString(), null,
            "Замечание направлено заказчику.");
    });

    [Authorize(Roles = ExpertSide)]
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> WithdrawDraft(Guid remarkId) => OnRemark(remarkId, (c, r) =>
    {
        if (!CanWorkOn(c, r.Section!))
            return Task.FromResult(Outcome.Deny);
        if (!r.IsDraft)
            throw new DomainException("Отозвать можно только черновик. Направленное замечание остаётся в истории.");

        c.Remarks.Remove(r);
        db.Remarks.Remove(r);
        return Task.FromResult(new Outcome("Remark.WithdrawDraft", nameof(Remark), r.Id.ToString(),
            Short(r.Text), "Черновик замечания отозван."));
    });

    [Authorize(Roles = Roles.Customer)]
    [HttpPost, ValidateAntiForgeryToken]
    [RequestSizeLimit(110 * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 110 * 1024 * 1024)]
    public Task<IActionResult> Respond(Guid remarkId, string? text, IFormFile? file) => OnRemark(remarkId, async (c, r) =>
    {
        if (c.CustomerOrganizationId != currentUser.OrganizationId)
            return Outcome.Deny;

        // Новая версия файла прикладывается к тому же документу, на который ссылается замечание,
        // поэтому связь «v1 → v2» сохраняется (п. 5.3: повторное рассмотрение актуальной версии).
        Guid? newVersionId = null;
        if (file is { Length: > 0 })
        {
            await using var stream = file.OpenReadStream();
            var check = await validator.CheckAsync(file.FileName, file.Length, stream);
            if (!check.IsValid)
                throw new DomainException(check.Error!);
            var stored = await storage.SaveAsync(stream);

            var document = r.FileVersion is { } old
                ? c.Project!.Documents.First(d => d.Id == old.DocumentFileId)
                : AddDocument(c, $"Ответ на замечание по разделу {r.Section!.Code}");

            var version = document.AddVersion(Path.GetFileName(file.FileName),
                string.IsNullOrEmpty(file.ContentType) ? "application/octet-stream" : file.ContentType,
                stored.SizeBytes, stored.Sha256, stored.StoragePath, currentUser.UserId!.Value, Now);
            db.FileVersions.Add(version);
            newVersionId = version.Id;
        }

        r.AddResponse(currentUser.UserId!.Value, text ?? "", newVersionId, Now);
        notify.ToUsers([r.AuthorUserId, c.GroupLeadUserId],
            $"Получен ответ на замечание ({c.Project!.RegistrationNumber}, раздел {r.Section!.Code})",
            Short(text) + (newVersionId is null ? "" : " Приложена новая версия файла."),
            Notifier.CaseLink(c.Id, $"remark-{r.Id}"));
        return new Outcome("Remark.Respond", nameof(Remark), r.Id.ToString(),
            newVersionId is null ? Short(text) : $"{Short(text)}; новая версия {newVersionId}",
            "Ответ направлен эксперту.");
    });

    [Authorize(Roles = ExpertSide)]
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Decide(Guid remarkId, bool accept, string? comment) => OnRemark(remarkId, async (c, r) =>
    {
        if (!CanWorkOn(c, r.Section!))
            return Outcome.Deny;

        if (accept)
            r.AcceptResponse(currentUser.UserId!.Value, string.IsNullOrWhiteSpace(comment) ? null : comment, Now);
        else
            r.RejectResponse(currentUser.UserId!.Value, comment ?? "", Now);

        await notify.ToRolesAsync(c.CustomerOrganizationId, [Roles.Customer],
            (accept ? "Ответ на замечание принят" : "Ответ на замечание не принят — нужен новый ответ")
            + $" ({c.Project!.RegistrationNumber}, раздел {r.Section!.Code})",
            Short(comment), Notifier.CaseLink(c.Id, $"remark-{r.Id}"));
        return new Outcome(accept ? "Remark.Accept" : "Remark.Reject", nameof(Remark), r.Id.ToString(),
            Short(comment), accept ? "Ответ принят." : "Ответ не принят, замечание возвращено заказчику.");
    });

    [Authorize(Roles = ExpertSide)]
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> CloseRemark(Guid remarkId) => OnRemark(remarkId, (c, r) =>
    {
        if (!CanWorkOn(c, r.Section!))
            return Task.FromResult(Outcome.Deny);
        r.Close();
        return Task.FromResult(new Outcome("Remark.Close", nameof(Remark), r.Id.ToString(), null, "Замечание закрыто."));
    });

    // ================= Вспомогательное =================

    /// <summary>Результат действия: что записать в журнал и какое сообщение показать.</summary>
    private sealed record Outcome(string Action, string EntityType, string? EntityId, string? Details, string Message)
    {
        public bool Forbidden { get; private init; }
        public string? Anchor { get; init; }
        public static readonly Outcome Deny = new("", "", null, null, "") { Forbidden = true };
    }

    /// <summary>
    /// Загрузить дело, выполнить действие, записать аудит и сохранить всё одной транзакцией.
    /// Нарушение бизнес-правила показывается пользователю как ошибка, без сохранения.
    /// </summary>
    private async Task<IActionResult> Execute(Guid caseId, Func<ExpertCase, Task<Outcome>> work, string? anchor = null)
    {
        var expertCase = await LoadCaseAsync(caseId);
        if (expertCase is null)
            return NotFound();

        Outcome outcome;
        try
        {
            outcome = await work(expertCase);
        }
        catch (DomainException ex)
        {
            TempData["Error"] = ex.Message;
            return RedirectToAction(nameof(Details), null, new { id = caseId }, anchor);
        }

        if (outcome.Forbidden)
            return Forbid();

        await audit.RecordAsync(outcome.Action, outcome.EntityType, outcome.EntityId, outcome.Details);
        TempData["Success"] = outcome.Message;
        return RedirectToAction(nameof(Details), null, new { id = caseId }, outcome.Anchor ?? anchor);
    }

    private async Task<IActionResult> OnRemark(Guid remarkId, Func<ExpertCase, Remark, Task<Outcome>> work)
    {
        // Фильтр изоляции действует и здесь: чужое замечание просто не найдётся.
        var caseId = await db.Remarks.Where(r => r.Id == remarkId).Select(r => (Guid?)r.ExpertCaseId).FirstOrDefaultAsync();
        if (caseId is null)
            return NotFound();

        return await Execute(caseId.Value, c => work(c, c.Remarks.Single(r => r.Id == remarkId)), $"remark-{remarkId}");
    }

    private Task<ExpertCase?> LoadCaseAsync(Guid id) => db.LoadCaseAsync(id);

    private async Task<CaseDetailsViewModel> BuildViewModelAsync(ExpertCase c)
    {
        var canManage = IsExpertOrgOf(c) && (currentUser.IsInRole(Roles.GroupLead) || currentUser.IsInRole(Roles.OrgAdmin));

        var userIds = new HashSet<Guid>();
        if (c.GroupLeadUserId is { } lead) userIds.Add(lead);
        foreach (var s in c.Sections)
        {
            if (s.ExpertUserId is { } e) userIds.Add(e);
            foreach (var a in s.Assignments) { userIds.Add(a.ExpertUserId); userIds.Add(a.AssignedByUserId); }
        }
        foreach (var r in c.Remarks)
        {
            userIds.Add(r.AuthorUserId);
            foreach (var m in r.Messages) userIds.Add(m.AuthorUserId);
        }

        var names = await db.Users.Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName);

        IReadOnlyList<ExpertOption> experts = [];
        IReadOnlyList<SelectListItem> leads = [];
        if (canManage)
        {
            var orgExperts = (await userManager.GetUsersInRoleAsync(Roles.Expert))
                .Where(u => u.OrganizationId == c.ExpertOrganizationId).OrderBy(u => u.FullName).ToList();
            var checks = await conflicts.CheckManyAsync(orgExperts.Select(u => u.Id), c.CustomerOrganizationId);
            experts = orgExperts.Select(u =>
            {
                var check = checks[u.Id];
                return new ExpertOption(u.Id, u.FullName, check.IsBlocked,
                    check.Reasons.Count > 0 ? string.Join("; ", check.Reasons) : null);
            }).ToList();

            leads = (await userManager.GetUsersInRoleAsync(Roles.GroupLead))
                .Where(u => u.OrganizationId == c.ExpertOrganizationId)
                .OrderBy(u => u.FullName)
                .Select(u => new SelectListItem(u.FullName, u.Id.ToString(), u.Id == c.GroupLeadUserId))
                .ToList();
        }

        var versions = c.Project!.Documents
            .OrderBy(d => d.Title)
            .SelectMany(d => d.Versions.OrderByDescending(v => v.VersionNumber)
                .Select(v => new SelectListItem($"{d.Title} — v{v.VersionNumber} ({v.OriginalFileName})", v.Id.ToString())))
            .ToList();

        var portalMessages = await db.PortalMessages
            .Include(m => m.AttemptLog)
            .Where(m => m.ExpertCaseId == c.Id)
            .OrderByDescending(m => m.CreatedAt)
            .AsNoTracking()
            .ToListAsync();

        return new CaseDetailsViewModel
        {
            PortalMessages = portalMessages,
            Case = c,
            UserNames = names,
            CurrentUserId = currentUser.UserId,
            CanManage = canManage,
            IsOrgAdmin = IsExpertOrgOf(c) && currentUser.IsInRole(Roles.OrgAdmin),
            IsCustomer = c.CustomerOrganizationId == currentUser.OrganizationId && currentUser.IsInRole(Roles.Customer),
            SignAsRole = !IsExpertOrgOf(c) ? null
                : currentUser.IsInRole(Roles.GroupLead) && c.GroupLeadUserId == currentUser.UserId ? Roles.GroupLead
                : currentUser.IsInRole(Roles.Signer) ? Roles.Signer
                : null,
            Experts = experts,
            GroupLeads = leads,
            FileVersions = versions
        };
    }

    private bool IsExpertOrgOf(ExpertCase c) => c.ExpertOrganizationId == currentUser.OrganizationId;

    private bool CanWorkOn(ExpertCase c, CaseSection section) =>
        IsExpertOrgOf(c) &&
        (section.ExpertUserId == currentUser.UserId ||
         currentUser.IsInRole(Roles.GroupLead) || currentUser.IsInRole(Roles.OrgAdmin));

    private async Task<bool> IsOrgUserInRoleAsync(Guid userId, string role)
    {
        var user = await userManager.FindByIdAsync(userId.ToString());
        return user is not null && user.OrganizationId == currentUser.OrganizationId &&
               await userManager.IsInRoleAsync(user, role);
    }

    private DocumentFile AddDocument(ExpertCase c, string title)
    {
        var document = DocumentFile.CreateFor(c.Project!, title);
        c.Project!.Documents.Add(document);
        db.DocumentFiles.Add(document);
        return document;
    }

    private static string? Short(string? text) =>
        text is null ? null : text.Length <= 80 ? text : text[..80] + "…";
}
