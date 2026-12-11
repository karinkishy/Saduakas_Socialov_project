using System.ComponentModel.DataAnnotations;
using Expertise.Domain.Cases;
using Expertise.Domain.Common;
using Expertise.Domain.Documents;
using Expertise.Domain.Organizations;

namespace Expertise.Domain.Projects;

public enum ProjectStatus
{
    [Display(Name = "Черновик")] Draft,
    [Display(Name = "Подан")] Submitted,
    [Display(Name = "Возвращён на доукомплектование")] ReturnedForCompletion,
    [Display(Name = "Принят в экспертизу")] Accepted
}

public enum ProjectStage
{
    [Display(Name = "Эскизный проект")] Sketch,
    [Display(Name = "Проект (П)")] Design,
    [Display(Name = "Рабочий проект (РП)")] WorkingDesign,
    [Display(Name = "Рабочая документация (РД)")] WorkingDocumentation
}

public enum ExpertiseType
{
    [Display(Name = "Комплексная вневедомственная")] Comprehensive,
    [Display(Name = "Отдельных разделов")] Partial,
    [Display(Name = "Повторная")] Repeated
}

/// <summary>Карточка проекта, поданного на экспертизу (п. 5.1 ТЗ).</summary>
public class Project : IOrganizationScoped
{
    public static readonly StateMachine<ProjectStatus> Flow = new StateMachine<ProjectStatus>()
        .Allow(ProjectStatus.Draft, ProjectStatus.Submitted)
        .Allow(ProjectStatus.Submitted, ProjectStatus.Accepted, ProjectStatus.ReturnedForCompletion)
        .Allow(ProjectStatus.ReturnedForCompletion, ProjectStatus.Submitted);

    /// <summary>Уникальный системный идентификатор.</summary>
    public Guid Id { get; set; } = Guid.CreateVersion7();

    /// <summary>Человекочитаемый регистрационный номер, например КВЭ-2026-00001.</summary>
    public required string RegistrationNumber { get; set; }

    public required string Name { get; set; }
    public required string ObjectAddress { get; set; }
    public string? DesignerName { get; set; }
    public ProjectStage Stage { get; set; }
    public ExpertiseType ExpertiseType { get; set; }

    public Guid CustomerOrganizationId { get; set; }
    public Organization? CustomerOrganization { get; set; }
    public Guid ExpertOrganizationId { get; set; }
    public Organization? ExpertOrganization { get; set; }

    public Guid CreatedByUserId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public ProjectStatus Status { get; private set; } = ProjectStatus.Draft;
    public string? ReturnReason { get; private set; }
    public DateTime? SubmittedAt { get; private set; }
    public DateTime? AcceptedAt { get; private set; }

    public List<DocumentFile> Documents { get; private set; } = [];
    public ExpertCase? Case { get; private set; }

    /// <summary>Заказчик может менять пакет документов только в черновике или после возврата.</summary>
    public bool CanEditPackage => Status is ProjectStatus.Draft or ProjectStatus.ReturnedForCompletion;

    public void Submit(DateTime now)
    {
        Flow.EnsureCanMove(Status, ProjectStatus.Submitted);
        if (Documents.Count == 0)
            throw new DomainException("Нельзя подать проект без документов.");

        Status = ProjectStatus.Submitted;
        SubmittedAt = now;
        ReturnReason = null;
    }

    public void ReturnForCompletion(string reason)
    {
        Flow.EnsureCanMove(Status, ProjectStatus.ReturnedForCompletion);
        if (string.IsNullOrWhiteSpace(reason))
            throw new DomainException("Укажите причину возврата.");

        Status = ProjectStatus.ReturnedForCompletion;
        ReturnReason = reason.Trim();
    }

    /// <summary>Принять проект в экспертизу: создаётся экспертное дело с типовыми разделами.</summary>
    public ExpertCase Accept(DateTime now)
    {
        Flow.EnsureCanMove(Status, ProjectStatus.Accepted);
        Status = ProjectStatus.Accepted;
        AcceptedAt = now;
        Case = new ExpertCase(this, now);
        return Case;
    }
}
