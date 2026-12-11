using System.Diagnostics;
using System.Security.Claims;
using Expertise.Domain.Common;
using Expertise.Infrastructure.Persistence;
using Expertise.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Expertise.Web.Controllers;

public class HomeController(AppDbContext db, ICurrentUser currentUser) : Controller
{
    public async Task<IActionResult> Index()
    {
        var orgName = await db.Organizations
            .Where(o => o.Id == currentUser.OrganizationId)
            .Select(o => o.Name)
            .FirstOrDefaultAsync() ?? "—";

        // Фильтр изоляции применяется автоматически — считаем только «свои» проекты.
        var byStatus = await db.Projects
            .GroupBy(p => p.Status)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count);

        var roles = User.FindAll(ClaimTypes.Role).Select(c => Roles.DisplayName(c.Value)).ToList();
        return View(new DashboardViewModel(currentUser.UserName ?? "—", orgName, roles, byStatus));
    }

    [AllowAnonymous]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error() =>
        View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
}
