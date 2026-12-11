using System.ComponentModel.DataAnnotations;
using Expertise.Domain.Common;

namespace Expertise.Domain.Integration;

public enum PortalMessageStatus
{
    [Display(Name = "В очереди")] Pending,
    [Display(Name = "Доставлено")] Delivered,
    [Display(Name = "Ошибка — попытки исчерпаны")] Failed
}

/// <summary>
/// Исходящее сообщение в госПортал (п. 5.5 ТЗ). Паттерн Transactional Outbox:
/// сообщение сохраняется в БД вместе с бизнес-изменением, а фоновый обработчик
/// отправляет его, повторяя попытки при сбоях с растущей паузой.
/// </summary>
public class PortalMessage : IOrganizationScoped
{
    public const string ConclusionType = "conclusion";

    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ExpertCaseId { get; set; }
    public Guid? ConclusionId { get; set; }

    /// <summary>Корреляционный идентификатор — по нему Портал распознаёт повторы одного сообщения.</summary>
    public Guid CorrelationId { get; set; } = Guid.NewGuid();

    public required string MessageType { get; set; }
    public required string PayloadJson { get; set; }
    public PortalMessageStatus Status { get; private set; } = PortalMessageStatus.Pending;
    public int Attempts { get; private set; }

    /// <summary>После скольких неудачных попыток сообщение переходит в «Ошибка».</summary>
    public int AttemptLimit { get; private set; }
    public DateTime NextAttemptAt { get; private set; }
    public string? LastError { get; private set; }
    public string? PortalReceipt { get; private set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? DeliveredAt { get; private set; }

    public Guid ExpertOrganizationId { get; set; }
    public Guid CustomerOrganizationId { get; set; }

    /// <summary>Журнал попыток: время запроса и ответа, результат.</summary>
    public List<PortalAttempt> AttemptLog { get; private set; } = [];

    public bool IsActive => Status != PortalMessageStatus.Failed;

    public void ScheduleFirstAttempt(DateTime now, int maxAttempts)
    {
        NextAttemptAt = now;
        AttemptLimit = maxAttempts;
    }

    /// <summary>Пауза перед следующей попыткой: 5, 10, 20, 40 с … но не больше 5 минут.</summary>
    public static TimeSpan Backoff(int attempt, TimeSpan baseDelay) =>
        TimeSpan.FromSeconds(Math.Min(baseDelay.TotalSeconds * Math.Pow(2, attempt - 1), 300));

    public void RecordSuccess(string? receipt, DateTime requestAt, DateTime responseAt)
    {
        EnsurePending();
        Attempts++;
        AttemptLog.Add(PortalAttempt.Create(this, requestAt, responseAt, true, receipt, null));
        Status = PortalMessageStatus.Delivered;
        PortalReceipt = receipt;
        DeliveredAt = responseAt;
        LastError = null;
    }

    public void RecordFailure(string error, DateTime requestAt, DateTime responseAt, TimeSpan baseDelay)
    {
        EnsurePending();
        if (error.Length > 1000)
            error = error[..1000];
        Attempts++;
        AttemptLog.Add(PortalAttempt.Create(this, requestAt, responseAt, false, null, error));
        LastError = error;

        if (Attempts >= AttemptLimit)
            Status = PortalMessageStatus.Failed;
        else
            NextAttemptAt = responseAt + Backoff(Attempts, baseDelay);
    }

    /// <summary>Ручной повтор после исчерпания попыток: даётся ещё одна серия, журнал сохраняется.</summary>
    public void Retry(DateTime now, int maxAttempts)
    {
        if (Status != PortalMessageStatus.Failed)
            throw new DomainException("Повторить можно только сообщение, по которому исчерпаны попытки.");
        Status = PortalMessageStatus.Pending;
        NextAttemptAt = now;
        AttemptLimit = Attempts + maxAttempts;
    }

    private void EnsurePending()
    {
        if (Status != PortalMessageStatus.Pending)
            throw new DomainException("Сообщение уже обработано.");
    }
}

public class PortalAttempt
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid PortalMessageId { get; set; }
    public PortalMessage? Message { get; set; }
    public int AttemptNumber { get; set; }
    public DateTime RequestAt { get; set; }
    public DateTime ResponseAt { get; set; }
    public bool Success { get; set; }
    public string? Receipt { get; set; }
    public string? Error { get; set; }

    public int DurationMs => (int)(ResponseAt - RequestAt).TotalMilliseconds;

    internal static PortalAttempt Create(PortalMessage m, DateTime requestAt, DateTime responseAt,
        bool success, string? receipt, string? error) => new()
    {
        PortalMessageId = m.Id,
        // Номер берём из счётчика, а не из журнала: журнал может быть не загружен из БД.
        AttemptNumber = m.Attempts,
        RequestAt = requestAt,
        ResponseAt = responseAt,
        Success = success,
        Receipt = receipt,
        Error = error
    };
}
