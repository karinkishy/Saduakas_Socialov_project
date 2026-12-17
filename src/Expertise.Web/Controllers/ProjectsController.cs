using Expertise.Domain.Common;
using Expertise.Domain.Documents;
using Expertise.Domain.Organizations;
using Expertise.Domain.Projects;
using Expertise.Infrastructure.Audit;
using Expertise.Infrastructure.Files;
using Expertise.Infrastructure.Notifications;
using Expertise.Infrastructure.Persistence;
using Expertise.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;

namespace Expertise.Web.Controllers;

public class ProjectsController(
    AppDbContext db,
    ICurrentUser currentUser,
    IAuditService audit,
    IFileStorage storage,
    FileValidator validator,
    Notifier notify,
    TimeProvider clock) : Controller
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    // ---------- Реестр и карточка ----------

    public async Task<IActionResult> Index()
    {
        // Никакого «where OrganizationId» здесь нет — изоляцию обеспечивает глобальный фильтр DbContext.
        var projects = await db.Projects
            .Include(p => p.CustomerOrganization)
            .Include(p => p.ExpertOrganization)
            .OrderByDescending(p => p.RegistrationNumber)
            .AsNoTracking()
            .ToListAsync();
        return View(projects);
    }

    public async Task<IActionResult> Details(Guid id)
    {
        var project = await LoadProjectAsync(id);
        if (project is null)
            return NotFound(); // чужой проект для пользователя просто «не существует»

        await audit.RecordAsync("Project.View", nameof(Project), id.ToString());
        ViewBag.ContractStatus = await db.Contracts.Where(c => c.ProjectId == id)
            .Select(c => (Expertise.Domain.Contracts.ContractStatus?)c.Status).FirstOrDefaultAsync();
        return View(project);
    }

    // ---------- Регистрация проекта (заказчик) ----------

    [Authorize(Roles = Roles.Customer)]
    [HttpGet]
    public async Task<IActionResult> Create() =>
        View(await FillOrganizationsAsync(new ProjectCreateViewModel()));

    [Authorize(Roles = Roles.Customer)]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(ProjectCreateViewModel model)
    {
        var expertOrgExists = await db.Organizations.AnyAsync(o =>
            o.Id == model.ExpertOrganizationId && o.Type == OrganizationType.ExpertOrganization);
        if (!expertOrgExists)
            ModelState.AddModelError(nameof(model.ExpertOrganizationId), "Выберите экспертную организацию из списка.");

        if (!ModelState.IsValid)
            return View(await FillOrganizationsAsync(model));

        var project = new Project
        {
            RegistrationNumber = await ProjectNumbering.NextAsync(db, Now),
            Name = model.Name.Trim(),
            ObjectAddress = model.ObjectAddress.Trim(),
            DesignerName = model.DesignerName?.Trim(),
            Stage = model.Stage,
            ExpertiseType = model.ExpertiseType,
            ExpertOrganizationId = model.ExpertOrganizationId!.Value,
            CustomerOrganizationId = currentUser.OrganizationId!.Value,
            CreatedByUserId = currentUser.UserId!.Value,
            CreatedAt = Now
        };
        db.Projects.Add(project);
        await audit.RecordAsync("Project.Create", nameof(Project), project.Id.ToString(), project.RegistrationNumber);

        TempData["Success"] = $"Проект зарегистрирован под номером {project.RegistrationNumber}. Загрузите документы и подайте его.";
        return RedirectToAction(nameof(Details), new { id = project.Id });
    }

    // ---------- Документы ----------

    [Authorize(Roles = Roles.Customer)]
    [HttpPost]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(110 * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 110 * 1024 * 1024)]
    public async Task<IActionResult> Upload(Guid id, IFormFile? file, string? title, Guid? documentId)
    {
        var project = await LoadProjectAsync(id);
        if (project is null || !IsCustomerOf(project))
            return NotFound();

        if (!project.CanEditPackage)
            return Fail(id, "Пакет документов можно менять только в черновике или после возврата на доукомплектование.");
        if (file is null)
            return Fail(id, "Выберите файл.");

        await using var stream = file.OpenReadStream();
        var check = await validator.CheckAsync(file.FileName, file.Length, stream);
        if (!check.IsValid)
        {
            await audit.RecordAsync("Document.Rejected", nameof(Project), id.ToString(), $"{file.FileName}: {check.Error}");
            return Fail(id, check.Error!);
        }

        var stored = await storage.SaveAsync(stream);

        DocumentFile? document;
        if (documentId is { } docId)
        {
            document = project.Documents.FirstOrDefault(d => d.Id == docId);
            if (document is null)
                return NotFound();
        }
        else
        {
            document = DocumentFile.CreateFor(project,
                string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(file.FileName) : title.Trim());
            db.DocumentFiles.Add(document);
        }

        var version = document.AddVersion(Path.GetFileName(file.FileName),
            string.IsNullOrEmpty(file.ContentType) ? "application/octet-stream" : file.ContentType,
            stored.SizeBytes, stored.Sha256, stored.StoragePath, currentUser.UserId!.Value, Now);
        db.FileVersions.Add(version);

        await audit.RecordAsync("Document.Upload", nameof(FileVersion), version.Id.ToString(),
            $"{document.Title} v{version.VersionNumber}, sha256={stored.Sha256}");

        TempData["Success"] = $"Файл загружен: «{document.Title}», версия {version.VersionNumber}.";
        return RedirectToAction(nameof(Details), new { id });
    }

    public async Task<IActionResult> Download(Guid versionId)
    {
        // Фильтр на FileVersion проверяет организацию через родительский документ.
        var version = await db.FileVersions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == versionId);
        if (version is null)
            return NotFound();

        await audit.RecordAsync("Document.Download", nameof(FileVersion), versionId.ToString(), version.OriginalFileName);
        return File(storage.OpenRead(version.StoragePath), version.ContentType, version.OriginalFileName);
    }

    // ---------- Смена статуса ----------

    [Authorize(Roles = Roles.Customer)]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> Submit(Guid id) =>
        ChangeStatusAsync(id, IsCustomerOf, p => p.Submit(Now), "Project.Submit", "Проект подан на экспертизу.",
            notifyAfter: p => notify.ToRolesAsync(p.ExpertOrganizationId, [Roles.GroupLead, Roles.OrgAdmin],
                $"Подан проект {p.RegistrationNumber} — проверьте комплектность",
                $"{p.Name}. Заказчик: {p.CustomerOrganization?.Name}.", Notifier.ProjectLink(p.Id)));

    [Authorize(Roles = $"{Roles.GroupLead},{Roles.OrgAdmin}")]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> Accept(Guid id) =>
        ChangeStatusAsync(id, IsExpertOrgOf, p =>
        {
            var expertCase = p.Accept(Now);
            if (currentUser.IsInRole(Roles.GroupLead))
                expertCase.GroupLeadUserId = currentUser.UserId;
        }, "Project.Accept", "Проект принят, создано экспертное дело.",
            notifyAfter: p => notify.ToRolesAsync(p.CustomerOrganizationId, [Roles.Customer],
                $"Проект {p.RegistrationNumber} принят в экспертизу",
                $"Экспертная организация: {p.ExpertOrganization?.Name}.", Notifier.ProjectLink(p.Id)));

    [Authorize(Roles = $"{Roles.GroupLead},{Roles.OrgAdmin}")]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> Return(Guid id, string? reason) =>
        ChangeStatusAsync(id, IsExpertOrgOf, p => p.ReturnForCompletion(reason ?? ""),
            "Project.Return", "Проект возвращён на доукомплектование.", reason,
            notifyAfter: p => notify.ToRolesAsync(p.CustomerOrganizationId, [Roles.Customer],
                $"Проект {p.RegistrationNumber} возвращён на доукомплектование",
                $"Причина: {reason}", Notifier.ProjectLink(p.Id)));

    // ---------- Вспомогательное ----------

    private async Task<IActionResult> ChangeStatusAsync(Guid id, Func<Project, bool> isAllowed,
        Action<Project> change, string auditAction, string successMessage, string? details = null,
        Func<Project, Task>? notifyAfter = null)
    {
        var project = await LoadProjectAsync(id);
        if (project is null || !isAllowed(project))
            return NotFound();

        try
        {
            change(project);
        }
        catch (DomainException ex)
        {
            return Fail(id, ex.Message);
        }

        if (notifyAfter is not null)
            await notifyAfter(project);
        await audit.RecordAsync(auditAction, nameof(Project), id.ToString(), details);
        TempData["Success"] = successMessage;
        return RedirectToAction(nameof(Details), new { id });
    }

    private Task<Project?> LoadProjectAsync(Guid id) =>
        db.Projects
            .Include(p => p.CustomerOrganization)
            .Include(p => p.ExpertOrganization)
            .Include(p => p.Documents).ThenInclude(d => d.Versions)
            .Include(p => p.Case).ThenInclude(c => c!.Sections)
            .AsSplitQuery()
            .FirstOrDefaultAsync(p => p.Id == id);

    private bool IsCustomerOf(Project p) => p.CustomerOrganizationId == currentUser.OrganizationId;
    private bool IsExpertOrgOf(Project p) => p.ExpertOrganizationId == currentUser.OrganizationId;

    private IActionResult Fail(Guid id, string message)
    {
        TempData["Error"] = message;
        return RedirectToAction(nameof(Details), new { id });
    }

    private async Task<ProjectCreateViewModel> FillOrganizationsAsync(ProjectCreateViewModel model)
    {
        model.ExpertOrganizations = await db.Organizations
            .Where(o => o.Type == OrganizationType.ExpertOrganization)
            .OrderBy(o => o.Name)
            .Select(o => new SelectListItem(o.Name, o.Id.ToString()))
            .ToListAsync();
        return model;
    }
}
