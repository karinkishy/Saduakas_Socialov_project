using Expertise.Domain.Cases;
using Microsoft.EntityFrameworkCore;

namespace Expertise.Infrastructure.Persistence;

public static class CaseQueries
{
    /// <summary>Дело целиком: проект, документы, разделы, замечания, заключения и подписи.</summary>
    public static Task<ExpertCase?> LoadCaseAsync(this AppDbContext db, Guid id, CancellationToken ct = default) =>
        db.ExpertCases
            .Include(c => c.Project!).ThenInclude(p => p.Documents).ThenInclude(d => d.Versions)
            .Include(c => c.Project!).ThenInclude(p => p.CustomerOrganization)
            .Include(c => c.Project!).ThenInclude(p => p.ExpertOrganization)
            .Include(c => c.Sections).ThenInclude(s => s.Assignments)
            .Include(c => c.Remarks).ThenInclude(r => r.Messages)
            .Include(c => c.Remarks).ThenInclude(r => r.FileVersion)
            .Include(c => c.Conclusions).ThenInclude(k => k.Signatures)
            .AsSplitQuery()
            .FirstOrDefaultAsync(c => c.Id == id, ct);
}
