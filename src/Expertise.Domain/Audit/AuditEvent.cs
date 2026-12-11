namespace Expertise.Domain.Audit;

/// <summary>
/// Запись журнала аудита. Каждая запись хранит хеш предыдущей (хеш-цепочка),
/// поэтому изменение или удаление любой записи обнаруживается при проверке.
/// </summary>
public class AuditEvent
{
    public long Id { get; set; }
    public DateTime Timestamp { get; set; }
    public Guid? OrganizationId { get; set; }
    public Guid? UserId { get; set; }
    public string? UserName { get; set; }

    /// <summary>Действие, например Project.Create, Document.Download, Auth.Login.</summary>
    public required string Action { get; set; }

    public string? EntityType { get; set; }
    public string? EntityId { get; set; }
    public string? Details { get; set; }

    public required string PrevHash { get; set; }
    public string Hash { get; set; } = "";
}
