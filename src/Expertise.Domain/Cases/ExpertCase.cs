using System.ComponentModel.DataAnnotations;
using Expertise.Domain.Common;
using Expertise.Domain.Conclusions;
using Expertise.Domain.Projects;
using Expertise.Domain.Remarks;

namespace Expertise.Domain.Cases;

public enum CaseStatus
{
    [Display(Name = "Формирование группы")] TeamForming,
    [Display(Name = "На рассмотрении")] InReview,
    [Display(Name = "Подготовка заключения")] ConclusionPreparation,
    [Display(Name = "Заключение подписано")] Signed,
    [Display(Name = "Передано в Портал")] SentToPortal,
    [Display(Name = "Закрыто")] Closed
}

/// <summary>Экспертное дело (п. 5.2 ТЗ). Создаётся при принятии проекта.</summary>
public class ExpertCase : IOrganizationScoped
{
    public static readonly StateMachine<CaseStatus> Flow = new StateMachine<CaseStatus>()
        .Allow(CaseStatus.TeamForming, CaseStatus.InReview)
        .Allow(CaseStatus.InReview, CaseStatus.ConclusionPreparation)
        .Allow(CaseStatus.ConclusionPreparation, CaseStatus.InReview, CaseStatus.Signed)
        .Allow(CaseStatus.Signed, CaseStatus.SentToPortal, CaseStatus.ConclusionPreparation)
        .Allow(CaseStatus.SentToPortal, CaseStatus.Closed);

    /// <summary>Типовой состав разделов проектной документации.</summary>
    public static readonly (string Code, string Name)[] DefaultSections =
    [
        ("ПЗ", "Пояснительная записка"),
        ("АР", "Архитектурные решения"),
        ("КР", "Конструктивные решения"),
        ("ОВ", "Отопление, вентиляция и кондиционирование"),
        ("ВК", "Водоснабжение и канализация"),
        ("ЭС", "Электроснабжение"),
        ("ПОС", "Проект организации строительства"),
        ("СД", "Сметная документация")
    ];

    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ProjectId { get; set; }
    public Project? Project { get; set; }

    public Guid ExpertOrganizationId { get; set; }
    public Guid CustomerOrganizationId { get; set; }

    public Guid? GroupLeadUserId { get; set; }
    public DateOnly? DueDate { get; set; }
    public CaseStatus Status { get; private set; } = CaseStatus.TeamForming;
    public DateTime CreatedAt { get; set; }

    public List<CaseSection> Sections { get; private set; } = [];
    public List<Remark> Remarks { get; private set; } = [];
    public List<Conclusion> Conclusions { get; private set; } = [];

    private ExpertCase() { } // для EF Core

    public ExpertCase(Project project, DateTime now)
    {
        ProjectId = project.Id;
        Project = project;
        ExpertOrganizationId = project.ExpertOrganizationId;
        CustomerOrganizationId = project.CustomerOrganizationId;
        CreatedAt = now;
        foreach (var (code, name) in DefaultSections)
            Sections.Add(new CaseSection { ExpertCaseId = Id, Code = code, Name = name });
    }

    public void ChangeStatus(CaseStatus to)
    {
        Flow.EnsureCanMove(Status, to);

        if (to == CaseStatus.InReview && Status == CaseStatus.TeamForming)
        {
            if (GroupLeadUserId is null)
                throw new DomainException("Не назначен руководитель экспертной группы.");
            if (Sections.Any(s => s.ExpertUserId is null))
                throw new DomainException("Не на все разделы назначены эксперты.");
        }

        if (to == CaseStatus.ConclusionPreparation && Sections.Any(s => s.Status != SectionStatus.Closed))
            throw new DomainException("Заключение формируется только по закрытым разделам.");

        if (to == CaseStatus.InReview && Conclusions.Any(c => c.Status == ConclusionStatus.OnSigning))
            throw new DomainException("Заключение на подписании — сначала верните его на доработку.");

        if (to == CaseStatus.Signed && CurrentConclusion?.Status != ConclusionStatus.Signed)
            throw new DomainException("Нет подписанного заключения.");

        if (to == CaseStatus.ConclusionPreparation && Status == CaseStatus.Signed)
            throw new DomainException("Для исправления подписанного заключения используйте «Создать новую версию».");

        Status = to;
    }

    /// <summary>Действующая версия заключения (последняя, не заменённая).</summary>
    public Conclusion? CurrentConclusion =>
        Conclusions.Where(c => c.Status != ConclusionStatus.Superseded).MaxBy(c => c.VersionNumber);

    /// <summary>Создать черновик заключения по итогам закрытых разделов.</summary>
    public Conclusion CreateConclusion(ConclusionResult result, string text, DateTime now)
    {
        if (Status != CaseStatus.ConclusionPreparation)
            throw new DomainException("Заключение формируется на этапе «Подготовка заключения».");
        if (CurrentConclusion is not null)
            throw new DomainException("У дела уже есть действующая версия заключения.");

        var version = (Conclusions.Count == 0 ? 0 : Conclusions.Max(c => c.VersionNumber)) + 1;
        var conclusion = new Conclusion(this, version, result, text, now);
        Conclusions.Add(conclusion);
        return conclusion;
    }

    /// <summary>Все обязательные подписи собраны — дело переходит в «Заключение подписано».</summary>
    public void CompleteSigning() => ChangeStatus(CaseStatus.Signed);

    /// <summary>Портал подтвердил получение заключения (есть квитанция).</summary>
    public void MarkSentToPortal() => ChangeStatus(CaseStatus.SentToPortal);

    /// <summary>Закрыть дело после передачи результата в Портал.</summary>
    public void Close() => ChangeStatus(CaseStatus.Closed);

    /// <summary>
    /// Исправление подписанного заключения (п. 5.4: «исправление — через новую версию»).
    /// Подписанная версия остаётся в истории со статусом «Заменено», создаётся новый черновик.
    /// </summary>
    public Conclusion StartCorrection(DateTime now)
    {
        if (Status != CaseStatus.Signed)
            throw new DomainException("Новая версия создаётся для подписанного, но ещё не отправленного заключения.");
        var signed = CurrentConclusion ?? throw new DomainException("Нет подписанного заключения.");

        signed.MarkSuperseded();
        Flow.EnsureCanMove(Status, CaseStatus.ConclusionPreparation);
        Status = CaseStatus.ConclusionPreparation;
        return CreateConclusion(signed.Result, signed.Text, now);
    }

    /// <summary>Создать замечание по разделу. Замечания пишутся только пока дело на рассмотрении.</summary>
    public Remark AddRemark(CaseSection section, Guid authorUserId, string text, RemarkCategory category, DateTime now)
    {
        if (Status != CaseStatus.InReview)
            throw new DomainException("Замечания можно создавать, только когда дело на рассмотрении.");
        if (section.ExpertCaseId != Id)
            throw new DomainException("Раздел не относится к этому делу.");
        if (section.Status != SectionStatus.InReview)
            throw new DomainException($"Раздел {section.Code} не на рассмотрении.");

        var remark = new Remark(this, section, authorUserId, text, category, now);
        Remarks.Add(remark);
        return remark;
    }

    /// <summary>Закрыть раздел можно, только когда все его замечания закрыты.</summary>
    public void CloseSection(CaseSection section)
    {
        if (Status != CaseStatus.InReview)
            throw new DomainException("Закрывать разделы можно, только когда дело на рассмотрении.");

        var open = Remarks.Count(r => r.CaseSectionId == section.Id && r.Status != RemarkStatus.Closed);
        if (open > 0)
            throw new DomainException($"В разделе {section.Code} есть незакрытые замечания: {open}.");

        section.Close();
    }
}

public enum SectionStatus
{
    [Display(Name = "Эксперт не назначен")] NotAssigned,
    [Display(Name = "На рассмотрении")] InReview,
    [Display(Name = "Закрыт")] Closed
}

/// <summary>Раздел проектной документации внутри экспертного дела.</summary>
public class CaseSection
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ExpertCaseId { get; set; }
    public ExpertCase? ExpertCase { get; set; }

    public required string Code { get; set; }
    public required string Name { get; set; }
    public Guid? ExpertUserId { get; private set; }
    public DateOnly? DueDate { get; set; }
    public SectionStatus Status { get; private set; } = SectionStatus.NotAssigned;

    /// <summary>История назначений и замен экспертов.</summary>
    public List<SectionAssignment> Assignments { get; private set; } = [];

    public void AssignExpert(Guid expertUserId, Guid assignedByUserId, string reason, DateTime now)
    {
        if (Status == SectionStatus.Closed)
            throw new DomainException("Раздел закрыт — назначение невозможно.");
        if (string.IsNullOrWhiteSpace(reason))
            throw new DomainException("Укажите основание назначения.");

        foreach (var active in Assignments.Where(a => a.RevokedAt is null))
            active.RevokedAt = now;

        Assignments.Add(new SectionAssignment
        {
            CaseSectionId = Id,
            ExpertUserId = expertUserId,
            AssignedByUserId = assignedByUserId,
            Reason = reason.Trim(),
            AssignedAt = now
        });
        ExpertUserId = expertUserId;
        Status = SectionStatus.InReview;
    }

    /// <summary>Закрыть раздел. Проверка «все замечания закрыты» выполняется сервисом дела.</summary>
    public void Close()
    {
        if (Status != SectionStatus.InReview)
            throw new DomainException("Закрыть можно только раздел, находящийся на рассмотрении.");
        Status = SectionStatus.Closed;
    }
}

public class SectionAssignment
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid CaseSectionId { get; set; }
    public CaseSection? Section { get; set; }
    public Guid ExpertUserId { get; set; }
    public Guid AssignedByUserId { get; set; }
    public required string Reason { get; set; }
    public DateTime AssignedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
}

/// <summary>Правило конфликта интересов: эксперт ↔ организация заказчика.</summary>
public class ConflictOfInterestRule
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ExpertUserId { get; set; }
    public Guid CustomerOrganizationId { get; set; }
    public required string Reason { get; set; }

    /// <summary>true — назначение запрещено; false — только предупреждение.</summary>
    public bool IsBlocking { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
