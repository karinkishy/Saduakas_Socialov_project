using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using Expertise.Domain.Cases;
using Expertise.Domain.Common;
using Expertise.Domain.Documents;

namespace Expertise.Domain.Remarks;

public enum RemarkStatus
{
    [Display(Name = "Подготовлено")] Prepared,
    [Display(Name = "Направлено")] Sent,
    [Display(Name = "Ответ получен")] ResponseReceived,
    [Display(Name = "Принято")] Accepted,
    [Display(Name = "Не принято")] Rejected,
    [Display(Name = "Закрыто")] Closed
}

public enum RemarkCategory
{
    [Display(Name = "Критическое")] Critical,
    [Display(Name = "Существенное")] Significant,
    [Display(Name = "Незначительное")] Minor
}

public enum RemarkMessageKind
{
    [Display(Name = "Комментарий эксперта")] ExpertNote,
    [Display(Name = "Ответ заказчика")] CustomerResponse,
    [Display(Name = "Решение эксперта")] Decision
}

/// <summary>Замечание эксперта (п. 5.3 ТЗ), привязанное к разделу, файлу, версии и листу.</summary>
public class Remark : IOrganizationScoped
{
    public static readonly StateMachine<RemarkStatus> Flow = new StateMachine<RemarkStatus>()
        .Allow(RemarkStatus.Prepared, RemarkStatus.Sent)
        .Allow(RemarkStatus.Sent, RemarkStatus.ResponseReceived)
        .Allow(RemarkStatus.ResponseReceived, RemarkStatus.Accepted, RemarkStatus.Rejected)
        .Allow(RemarkStatus.Rejected, RemarkStatus.ResponseReceived)
        .Allow(RemarkStatus.Accepted, RemarkStatus.Closed);

    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ExpertCaseId { get; set; }
    public ExpertCase? ExpertCase { get; set; }
    public Guid CaseSectionId { get; set; }
    public CaseSection? Section { get; set; }

    /// <summary>Версия файла, к которой относится замечание.</summary>
    public Guid? FileVersionId { get; set; }
    public FileVersion? FileVersion { get; set; }

    /// <summary>Лист / узел документа, например «Лист 12, узел 3».</summary>
    public string? PageRef { get; set; }

    public required string Text { get; set; }
    public string? NormativeReference { get; set; }
    public RemarkCategory Category { get; set; }
    public DateOnly? ResponseDueDate { get; set; }
    public RemarkStatus Status { get; private set; } = RemarkStatus.Prepared;
    public Guid AuthorUserId { get; set; }
    public DateTime CreatedAt { get; set; }

    public Guid ExpertOrganizationId { get; set; }
    public Guid CustomerOrganizationId { get; set; }

    /// <summary>Неизменяемая история переписки по замечанию.</summary>
    public List<RemarkMessage> Messages { get; private set; } = [];

    private Remark() { } // для EF Core

    [SetsRequiredMembers]
    public Remark(ExpertCase expertCase, CaseSection section, Guid authorUserId, string text,
        RemarkCategory category, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new DomainException("Текст замечания не может быть пустым.");

        ExpertCaseId = expertCase.Id;
        CaseSectionId = section.Id;
        ExpertOrganizationId = expertCase.ExpertOrganizationId;
        CustomerOrganizationId = expertCase.CustomerOrganizationId;
        AuthorUserId = authorUserId;
        Text = text.Trim();
        Category = category;
        CreatedAt = now;
    }

    /// <summary>Черновик (ещё не направленный заказчику) можно отозвать — история при этом не теряется.</summary>
    public bool IsDraft => Status == RemarkStatus.Prepared;

    /// <summary>Заказчик видит замечание только после того, как его направили.</summary>
    public bool IsVisibleToCustomer => Status != RemarkStatus.Prepared;

    public void Send() => Move(RemarkStatus.Sent);

    public void AddResponse(Guid customerUserId, string text, Guid? newFileVersionId, DateTime now)
    {
        Move(RemarkStatus.ResponseReceived);
        AddMessage(customerUserId, RemarkMessageKind.CustomerResponse, text, newFileVersionId, now);
    }

    public void AcceptResponse(Guid expertUserId, string? comment, DateTime now)
    {
        Move(RemarkStatus.Accepted);
        AddMessage(expertUserId, RemarkMessageKind.Decision, comment ?? "Ответ принят.", null, now);
    }

    public void RejectResponse(Guid expertUserId, string comment, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(comment))
            throw new DomainException("Укажите, почему ответ не принят.");
        Move(RemarkStatus.Rejected);
        AddMessage(expertUserId, RemarkMessageKind.Decision, comment, null, now);
    }

    public void Close() => Move(RemarkStatus.Closed);

    private void Move(RemarkStatus to)
    {
        Flow.EnsureCanMove(Status, to);
        Status = to;
    }

    private void AddMessage(Guid authorId, RemarkMessageKind kind, string text, Guid? fileVersionId, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new DomainException("Текст сообщения не может быть пустым.");
        Messages.Add(new RemarkMessage
        {
            RemarkId = Id,
            AuthorUserId = authorId,
            Kind = kind,
            Text = text.Trim(),
            FileVersionId = fileVersionId,
            CreatedAt = now
        });
    }
}

public class RemarkMessage
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid RemarkId { get; set; }
    public Remark? Remark { get; set; }
    public Guid AuthorUserId { get; set; }
    public RemarkMessageKind Kind { get; set; }
    public required string Text { get; set; }
    public Guid? FileVersionId { get; set; }
    public DateTime CreatedAt { get; set; }
}
