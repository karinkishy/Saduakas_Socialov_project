using System.ComponentModel.DataAnnotations;
using Expertise.Domain.Cases;
using Expertise.Domain.Conclusions;
using Expertise.Infrastructure.Conclusions;
using Expertise.Infrastructure.Signing;
using Expertise.Domain.Documents;
using Expertise.Domain.Projects;
using Expertise.Domain.Remarks;
using Microsoft.AspNetCore.Mvc.Rendering;

namespace Expertise.Web.Models;

public record CaseListItem(
    Guid Id,
    string RegistrationNumber,
    string ProjectName,
    CaseStatus Status,
    DateOnly? DueDate,
    int SectionsClosed,
    int SectionsTotal,
    int MySections,
    int AwaitingDecision,
    int AwaitingResponse,
    bool AwaitingSignature);

/// <summary>Эксперт в списке выбора вместе с результатом проверки конфликта интересов.</summary>
public record ExpertOption(Guid Id, string Name, bool IsBlocked, string? Note);

public class CaseDetailsViewModel
{
    public required ExpertCase Case { get; init; }
    public Project Project => Case.Project!;
    public required IReadOnlyDictionary<Guid, string> UserNames { get; init; }
    public Guid? CurrentUserId { get; init; }

    /// <summary>Руководитель группы или администратор экспертной организации этого дела.</summary>
    public bool CanManage { get; init; }

    public bool IsOrgAdmin { get; init; }

    /// <summary>Пользователь — заказчик по этому делу.</summary>
    public bool IsCustomer { get; init; }

    /// <summary>В какой роли текущий пользователь может подписать заключение (null — не может).</summary>
    public string? SignAsRole { get; init; }

    /// <summary>Сообщения в Портал по этому делу, новые сверху.</summary>
    public IReadOnlyList<Expertise.Domain.Integration.PortalMessage> PortalMessages { get; init; } = [];

    public IReadOnlyList<ExpertOption> Experts { get; init; } = [];
    public IReadOnlyList<SelectListItem> GroupLeads { get; init; } = [];
    public IReadOnlyList<SelectListItem> FileVersions { get; init; } = [];

    /// <summary>Заказчик не видит черновики замечаний.</summary>
    public IEnumerable<Remark> VisibleRemarks =>
        (IsCustomer ? Case.Remarks.Where(r => r.IsVisibleToCustomer) : Case.Remarks)
        .OrderBy(r => r.CreatedAt);

    public string NameOf(Guid? userId) =>
        userId is { } id && UserNames.TryGetValue(id, out var name) ? name : "—";

    /// <summary>Работать с разделом может назначенный на него эксперт или руководство группы.</summary>
    public bool CanWorkOn(CaseSection section) =>
        !IsCustomer && CurrentUserId is not null && (section.ExpertUserId == CurrentUserId || CanManage);

    public FileVersion? LatestVersionOf(FileVersion version) =>
        Project.Documents.FirstOrDefault(d => d.Id == version.DocumentFileId)?.CurrentVersion;

    public string DocumentTitleOf(FileVersion version) =>
        Project.Documents.FirstOrDefault(d => d.Id == version.DocumentFileId)?.Title ?? "Документ";

    public FileVersion? FindVersion(Guid? versionId) =>
        versionId is null ? null : Project.Documents.SelectMany(d => d.Versions).FirstOrDefault(v => v.Id == versionId);
}

public class RemarkInput
{
    public Guid SectionId { get; set; }
    public Guid? FileVersionId { get; set; }

    [StringLength(100)]
    public string? PageRef { get; set; }

    [Required(ErrorMessage = "Опишите суть замечания")]
    public string Text { get; set; } = "";

    [StringLength(500)]
    public string? NormativeReference { get; set; }

    public RemarkCategory Category { get; set; } = RemarkCategory.Significant;
    public DateOnly? ResponseDueDate { get; set; }
}

public record ConclusionPrintViewModel(
    Conclusion Conclusion,
    ConclusionSnapshot Snapshot,
    ConclusionVerification? Verification);
