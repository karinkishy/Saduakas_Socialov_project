using Microsoft.EntityFrameworkCore;

namespace Expertise.Infrastructure.Persistence;

public static class ProjectNumbering
{
    /// <summary>
    /// Следующий регистрационный номер вида КВЭ-2026-00001.
    /// Нумерация сквозная по всем организациям, поэтому фильтр изоляции здесь отключён.
    /// Уникальность дополнительно гарантирует уникальный индекс в БД.
    /// </summary>
    public static async Task<string> NextAsync(AppDbContext db, DateTime now, CancellationToken ct = default)
    {
        var prefix = $"КВЭ-{now:yyyy}-";
        var last = await db.Projects.IgnoreQueryFilters()
            .Where(p => p.RegistrationNumber.StartsWith(prefix))
            .OrderByDescending(p => p.RegistrationNumber)
            .Select(p => p.RegistrationNumber)
            .FirstOrDefaultAsync(ct);

        var next = last is null ? 1 : int.Parse(last[prefix.Length..]) + 1;
        return $"{prefix}{next:D5}";
    }
}
