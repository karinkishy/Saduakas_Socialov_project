using Expertise.Domain.Common;
using Expertise.Infrastructure.Audit;
using Expertise.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Expertise.Web.Controllers;

/// <summary>Журнал аудита своей организации и проверка целостности хеш-цепочки.</summary>
[Authorize(Roles = $"{Roles.Auditor},{Roles.OrgAdmin},{Roles.SystemAdmin}")]
public class AuditController(AppDbContext db, IAuditService audit) : Controller
{
    public async Task<IActionResult> Index()
    {
        var events = await db.AuditEvents
            .OrderByDescending(e => e.Id)
            .Take(200)
            .AsNoTracking()
            .ToListAsync();
        return View(events);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Verify()
    {
        var result = await audit.VerifyChainAsync();
        if (result.IsValid)
            TempData["Success"] = $"Журнал цел: проверено записей — {result.CheckedCount}.";
        else
            TempData["Error"] = $"Нарушена целостность журнала! Первая повреждённая запись: №{result.BrokenEventId}.";

        await audit.RecordAsync("Audit.Verify", details: result.IsValid ? "ok" : $"broken at {result.BrokenEventId}");
        return RedirectToAction(nameof(Index));
    }
}
