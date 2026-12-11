using System.Security.Cryptography;
using System.Text;
using Expertise.Domain.Audit;
using Expertise.Domain.Common;
using Expertise.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Expertise.Infrastructure.Audit;

/// <summary>От чьего имени записать событие, если пользователь ещё не вошёл (например, при входе).</summary>
public record AuditActor(Guid? UserId, Guid? OrganizationId, string? UserName);

public record AuditVerificationResult(bool IsValid, int CheckedCount, long? BrokenEventId);

public interface IAuditService
{
    /// <summary>
    /// Добавляет событие в журнал и сохраняет его вместе со всеми ожидающими изменениями
    /// контекста одним SaveChanges — бизнес-изменение и запись аудита атомарны.
    /// </summary>
    Task RecordAsync(string action, string? entityType = null, string? entityId = null,
        string? details = null, AuditActor? actor = null, CancellationToken ct = default);

    /// <summary>Пересчитывает всю хеш-цепочку и находит первую повреждённую запись.</summary>
    Task<AuditVerificationResult> VerifyChainAsync(CancellationToken ct = default);
}

public class AuditService(AppDbContext db, ICurrentUser currentUser, TimeProvider clock) : IAuditService
{
    public static readonly string GenesisHash = new('0', 64);

    // Цепочка общая для всей системы, поэтому записи добавляем строго по одной.
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public async Task RecordAsync(string action, string? entityType = null, string? entityId = null,
        string? details = null, AuditActor? actor = null, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var prevHash = await db.AuditEvents.IgnoreQueryFilters()
                .OrderByDescending(e => e.Id)
                .Select(e => e.Hash)
                .FirstOrDefaultAsync(ct) ?? GenesisHash;

            var ev = new AuditEvent
            {
                Timestamp = TruncateToMicroseconds(clock.GetUtcNow().UtcDateTime),
                OrganizationId = actor?.OrganizationId ?? currentUser.OrganizationId,
                UserId = actor?.UserId ?? currentUser.UserId,
                UserName = actor?.UserName ?? currentUser.UserName,
                Action = action,
                EntityType = entityType,
                EntityId = entityId,
                Details = details,
                PrevHash = prevHash
            };
            ev.Hash = ComputeHash(ev);

            db.AuditEvents.Add(ev);
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task<AuditVerificationResult> VerifyChainAsync(CancellationToken ct = default)
    {
        var expectedPrev = GenesisHash;
        var count = 0;

        await foreach (var ev in db.AuditEvents.IgnoreQueryFilters().AsNoTracking()
                           .OrderBy(e => e.Id).AsAsyncEnumerable().WithCancellation(ct))
        {
            count++;
            if (ev.PrevHash != expectedPrev || ev.Hash != ComputeHash(ev))
                return new AuditVerificationResult(false, count, ev.Id);
            expectedPrev = ev.Hash;
        }

        return new AuditVerificationResult(true, count, null);
    }

    public static string ComputeHash(AuditEvent e)
    {
        var data = string.Join('|',
            e.PrevHash, e.Timestamp.ToString("O"), e.OrganizationId, e.UserId, e.UserName,
            e.Action, e.EntityType, e.EntityId, e.Details);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(data)));
    }

    // PostgreSQL хранит время с точностью до микросекунд, а .NET — до 100 нс.
    // Без округления хеш после чтения из БД не совпал бы.
    private static DateTime TruncateToMicroseconds(DateTime value) =>
        new(value.Ticks - value.Ticks % 10, DateTimeKind.Utc);
}
