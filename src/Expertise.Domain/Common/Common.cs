namespace Expertise.Domain.Common;

/// <summary>Нарушение бизнес-правила (недопустимый переход статуса и т.п.).</summary>
public class DomainException(string message) : Exception(message);

/// <summary>
/// Сущность, принадлежащая паре «экспертная организация — заказчик».
/// Для таких сущностей DbContext включает глобальный фильтр изоляции данных:
/// пользователь видит запись, только если его организация — одна из двух сторон.
/// </summary>
public interface IOrganizationScoped
{
    Guid ExpertOrganizationId { get; }
    Guid CustomerOrganizationId { get; }
}

/// <summary>Текущий пользователь (реализация берёт данные из cookie авторизации).</summary>
public interface ICurrentUser
{
    Guid? UserId { get; }
    Guid? OrganizationId { get; }
    string? UserName { get; }
    bool IsInRole(string role);
}

/// <summary>
/// Простой конечный автомат: хранит разрешённые переходы между статусами.
/// Любой переход, который явно не разрешён, запрещён.
/// </summary>
public sealed class StateMachine<TStatus> where TStatus : struct, Enum
{
    private readonly Dictionary<TStatus, HashSet<TStatus>> _allowed = new();

    public StateMachine<TStatus> Allow(TStatus from, params TStatus[] to)
    {
        if (!_allowed.TryGetValue(from, out var set))
            _allowed[from] = set = [];
        set.UnionWith(to);
        return this;
    }

    public bool CanMove(TStatus from, TStatus to) =>
        _allowed.TryGetValue(from, out var set) && set.Contains(to);

    public IReadOnlyCollection<TStatus> NextFrom(TStatus from) =>
        _allowed.TryGetValue(from, out var set) ? set : [];

    public void EnsureCanMove(TStatus from, TStatus to)
    {
        if (!CanMove(from, to))
            throw new DomainException($"Недопустимый переход статуса: {from} → {to}.");
    }
}

/// <summary>Роли пользователей (раздел 4 ТЗ).</summary>
public static class Roles
{
    public const string SystemAdmin = "SystemAdmin";
    public const string OrgAdmin = "OrgAdmin";
    public const string GroupLead = "GroupLead";
    public const string Expert = "Expert";
    public const string Signer = "Signer";
    public const string Customer = "Customer";
    public const string Auditor = "Auditor";
    public const string Support = "Support";

    public static readonly string[] All =
        [SystemAdmin, OrgAdmin, GroupLead, Expert, Signer, Customer, Auditor, Support];

    public static string DisplayName(string role) => role switch
    {
        SystemAdmin => "Системный администратор оператора",
        OrgAdmin => "Администратор экспертной организации",
        GroupLead => "Руководитель экспертной группы",
        Expert => "Эксперт по разделу",
        Signer => "Подписант",
        Customer => "Заказчик / проектировщик",
        Auditor => "Аудитор",
        Support => "Специалист техподдержки",
        _ => role
    };
}
