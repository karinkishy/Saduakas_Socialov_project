using System.ComponentModel.DataAnnotations;
using Expertise.Domain.Common;
using Expertise.Domain.Projects;

namespace Expertise.Domain.Chat;

public enum ConversationKind
{
    /// <summary>Переписка заказчика и экспертной организации по проекту.</summary>
    Project,
    /// <summary>Обращение пользователя в техническую поддержку.</summary>
    Support
}

public enum SupportCategory
{
    [Display(Name = "Вход, пароль, ЭЦП")] Access,
    [Display(Name = "Загрузка и просмотр файлов")] Files,
    [Display(Name = "Обмен с Порталом")] Portal,
    [Display(Name = "Ошибка в работе системы")] Bug,
    [Display(Name = "Другое")] Other
}

public enum SupportStatus
{
    [Display(Name = "Новое")] New,
    [Display(Name = "В работе")] InProgress,
    [Display(Name = "Решено")] Resolved,
    [Display(Name = "Закрыто")] Closed
}

public enum AttachmentKind
{
    [Display(Name = "Фото")] Image,
    [Display(Name = "GIF")] Gif,
    [Display(Name = "Видео")] Video,
    [Display(Name = "Файл")] File
}

/// <summary>
/// Переписка: чат по проекту (заказчик ↔ экспертная организация) или обращение в техподдержку.
/// Видимость задаёт глобальный фильтр в AppDbContext: чат проекта — двум организациям проекта,
/// обращение — его автору и специалистам поддержки.
/// </summary>
public class Conversation
{
    public const int MaxTextLength = 4000;
    public const int MaxAttachments = 5;

    public static readonly StateMachine<SupportStatus> SupportFlow = new StateMachine<SupportStatus>()
        .Allow(SupportStatus.New, SupportStatus.InProgress, SupportStatus.Resolved, SupportStatus.Closed)
        .Allow(SupportStatus.InProgress, SupportStatus.Resolved, SupportStatus.Closed)
        .Allow(SupportStatus.Resolved, SupportStatus.InProgress, SupportStatus.Closed);

    public Guid Id { get; set; } = Guid.CreateVersion7();
    public ConversationKind Kind { get; private set; }

    /// <summary>Для обращения в поддержку — человекочитаемый номер, например ТП-00012.</summary>
    public string? Number { get; set; }

    public required string Subject { get; set; }

    public Guid? ProjectId { get; private set; }
    public Project? Project { get; set; }

    /// <summary>Стороны переписки по проекту. Для обращения обе равны организации автора.</summary>
    public Guid ExpertOrganizationId { get; private set; }
    public Guid CustomerOrganizationId { get; private set; }

    public Guid CreatedByUserId { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime LastMessageAt { get; private set; }

    public SupportCategory? Category { get; private set; }
    public SupportStatus? Status { get; private set; }
    public Guid? AssigneeUserId { get; private set; }
    public DateTime? ResolvedAt { get; private set; }

    public List<ChatMessage> Messages { get; private set; } = [];

    public bool IsSupport => Kind == ConversationKind.Support;
    public bool IsClosed => Status == SupportStatus.Closed;

    public static Conversation ForProject(Project project, Guid createdBy, DateTime now) => new()
    {
        Kind = ConversationKind.Project,
        Subject = $"{project.RegistrationNumber} — {project.Name}",
        ProjectId = project.Id,
        ExpertOrganizationId = project.ExpertOrganizationId,
        CustomerOrganizationId = project.CustomerOrganizationId,
        CreatedByUserId = createdBy,
        CreatedAt = now,
        LastMessageAt = now
    };

    public static Conversation ForSupport(string number, string subject, SupportCategory category,
        Guid userId, Guid organizationId, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(subject))
            throw new DomainException("Кратко опишите проблему в теме обращения.");
        return new Conversation
        {
            Kind = ConversationKind.Support,
            Number = number,
            Subject = subject.Trim().Length > 200 ? subject.Trim()[..200] : subject.Trim(),
            Category = category,
            Status = SupportStatus.New,
            ExpertOrganizationId = organizationId,
            CustomerOrganizationId = organizationId,
            CreatedByUserId = userId,
            CreatedAt = now,
            LastMessageAt = now
        };
    }

    /// <summary>
    /// Новое сообщение. В обращении сообщение специалиста берёт его в работу,
    /// а сообщение автора по решённому обращению снова открывает его.
    /// </summary>
    public ChatMessage Post(ChatAuthor author, string? text, IReadOnlyCollection<ChatAttachment> attachments, DateTime now)
    {
        text = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        if (text is null && attachments.Count == 0)
            throw new DomainException("Напишите сообщение или прикрепите файл.");
        if (text?.Length > MaxTextLength)
            throw new DomainException($"Сообщение длиннее {MaxTextLength} символов — разбейте его на несколько.");
        if (attachments.Count > MaxAttachments)
            throw new DomainException($"К одному сообщению можно прикрепить не больше {MaxAttachments} файлов.");
        if (IsClosed)
            throw new DomainException("Обращение закрыто. Создайте новое, если проблема повторилась.");

        if (IsSupport)
        {
            if (author.IsSupportAgent)
            {
                AssigneeUserId ??= author.UserId;
                if (Status == SupportStatus.New)
                    Status = SupportStatus.InProgress;
            }
            else if (Status == SupportStatus.Resolved)
            {
                Status = SupportStatus.InProgress;
                ResolvedAt = null;
            }
        }

        var message = new ChatMessage
        {
            ConversationId = Id,
            AuthorUserId = author.UserId,
            AuthorName = author.Name,
            AuthorOrganization = author.Organization,
            AuthorIsSupport = author.IsSupportAgent,
            Text = text,
            CreatedAt = now,
            Attachments = attachments.ToList()
        };
        Messages.Add(message);
        LastMessageAt = now;
        return message;
    }

    public void Assign(Guid agentUserId)
    {
        EnsureSupport();
        if (IsClosed)
            throw new DomainException("Обращение закрыто.");
        AssigneeUserId = agentUserId;
        if (Status == SupportStatus.New)
            Status = SupportStatus.InProgress;
    }

    /// <summary>Смена статуса обращения с отметкой в переписке.</summary>
    public ChatMessage ChangeStatus(SupportStatus status, string byName, DateTime now)
    {
        EnsureSupport();
        SupportFlow.EnsureCanMove(Status!.Value, status);
        Status = status;
        ResolvedAt = status == SupportStatus.Resolved ? now : status == SupportStatus.InProgress ? null : ResolvedAt;

        var note = new ChatMessage
        {
            ConversationId = Id,
            AuthorName = byName,
            IsSystem = true,
            Text = status switch
            {
                SupportStatus.InProgress => $"{byName}: обращение в работе",
                SupportStatus.Resolved => $"{byName}: проблема решена. Если она осталась — просто ответьте в этом чате.",
                SupportStatus.Closed => $"{byName}: обращение закрыто",
                _ => $"{byName}: статус «{status}»"
            },
            CreatedAt = now
        };
        Messages.Add(note);
        LastMessageAt = now;
        return note;
    }

    private void EnsureSupport()
    {
        if (!IsSupport)
            throw new DomainException("Действие доступно только для обращений в поддержку.");
    }
}

/// <summary>Кто пишет: снимок имени и организации на момент сообщения.</summary>
public record ChatAuthor(Guid UserId, string Name, string? Organization, bool IsSupportAgent);

public class ChatMessage
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ConversationId { get; set; }
    public Conversation? Conversation { get; set; }

    public Guid? AuthorUserId { get; set; }
    public required string AuthorName { get; set; }
    public string? AuthorOrganization { get; set; }
    public bool AuthorIsSupport { get; set; }

    /// <summary>Служебная отметка (смена статуса обращения), а не сообщение человека.</summary>
    public bool IsSystem { get; set; }

    public string? Text { get; set; }
    public DateTime CreatedAt { get; set; }
    public List<ChatAttachment> Attachments { get; set; } = [];
}

/// <summary>Вложение: фото, GIF, видео или документ. Сам файл — в хранилище по SHA-256.</summary>
public class ChatAttachment
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid MessageId { get; set; }
    public ChatMessage? Message { get; set; }

    public required string FileName { get; set; }
    public required string ContentType { get; set; }
    public AttachmentKind Kind { get; set; }
    public long SizeBytes { get; set; }
    public required string Sha256 { get; set; }
    public required string StoragePath { get; set; }
}

/// <summary>До какого момента пользователь прочитал переписку — для счётчика непрочитанных.</summary>
public class ChatReadMark
{
    public Guid ConversationId { get; set; }
    public Guid UserId { get; set; }
    public DateTime LastReadAt { get; set; }
}
