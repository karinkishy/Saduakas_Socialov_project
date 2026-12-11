using Expertise.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Expertise.Infrastructure.Cases;

/// <param name="IsBlocked">Назначение запрещено (есть запрещающее правило).</param>
/// <param name="Reasons">Причины — и запрещающие, и предупреждения.</param>
public record ConflictCheckResult(bool IsBlocked, IReadOnlyList<string> Reasons)
{
    public bool HasWarnings => !IsBlocked && Reasons.Count > 0;
    public static readonly ConflictCheckResult None = new(false, []);
}

/// <summary>Проверка конфликта интересов при назначении эксперта (п. 5.2 ТЗ).</summary>
public class ConflictOfInterestChecker(AppDbContext db)
{
    /// <summary>Результат для нескольких экспертов сразу — чтобы показать его в списке выбора.</summary>
    public async Task<Dictionary<Guid, ConflictCheckResult>> CheckManyAsync(
        IEnumerable<Guid> expertUserIds, Guid customerOrganizationId, CancellationToken ct = default)
    {
        var ids = expertUserIds.ToList();
        var rules = await db.ConflictOfInterestRules
            .Where(r => ids.Contains(r.ExpertUserId) && r.CustomerOrganizationId == customerOrganizationId)
            .AsNoTracking()
            .ToListAsync(ct);

        return ids.ToDictionary(id => id, id =>
        {
            var own = rules.Where(r => r.ExpertUserId == id).ToList();
            return own.Count == 0
                ? ConflictCheckResult.None
                : new ConflictCheckResult(own.Any(r => r.IsBlocking), own.Select(r => r.Reason).ToList());
        });
    }

    public async Task<ConflictCheckResult> CheckAsync(Guid expertUserId, Guid customerOrganizationId,
        CancellationToken ct = default) =>
        (await CheckManyAsync([expertUserId], customerOrganizationId, ct))[expertUserId];
}
