namespace Expertise.Domain.Notifications;

/// <summary>
/// Уведомление внутри системы (п. 5.1 ТЗ): о приёме и возврате проекта, новых замечаниях,
/// ответах, подписании, передаче в Портал, приближении сроков. Видно только адресату.
/// </summary>
public class Notification
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid UserId { get; set; }
    public required string Title { get; set; }
    public string? Text { get; set; }

    /// <summary>Локальная ссылка на объект, например «/Cases/Details/…#remarks».</summary>
    public string? Link { get; set; }

    /// <summary>Ключ для напоминаний, которые нельзя слать дважды (например, «срок раздела истекает»).</summary>
    public string? DedupKey { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? ReadAt { get; private set; }

    public bool IsRead => ReadAt is not null;

    public void MarkRead(DateTime now) => ReadAt ??= now;
}
