using Expertise.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Expertise.Web.Controllers;

/// <summary>
/// Уведомления пользователя. Фильтр в AppDbContext оставляет только уведомления текущего
/// пользователя, поэтому чужое уведомление по идентификатору не откроется.
/// </summary>
public class NotificationsController(AppDbContext db, TimeProvider clock) : Controller
{
    public async Task<IActionResult> Index(bool unread = false)
    {
        var query = db.Notifications.AsNoTracking();
        if (unread)
            query = query.Where(n => n.ReadAt == null);

        ViewData["UnreadOnly"] = unread;
        ViewData["UnreadCount"] = await db.Notifications.CountAsync(n => n.ReadAt == null);
        return View(await query.OrderByDescending(n => n.CreatedAt).Take(100).ToListAsync());
    }

    /// <summary>Отметить прочитанным и перейти к объекту уведомления.</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Open(Guid id)
    {
        var n = await db.Notifications.FirstOrDefaultAsync(x => x.Id == id);
        if (n is null)
            return NotFound();

        n.MarkRead(clock.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync();

        // Переходим только по локальным ссылкам — уведомление не может увести на чужой сайт.
        return Url.IsLocalUrl(n.Link) ? LocalRedirect(n.Link!) : RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ReadAll()
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var unread = await db.Notifications.Where(n => n.ReadAt == null).ToListAsync();
        foreach (var n in unread)
            n.MarkRead(now);
        await db.SaveChangesAsync();

        TempData["Success"] = unread.Count == 0 ? "Непрочитанных уведомлений нет." : $"Отмечено прочитанными: {unread.Count}.";
        return RedirectToAction(nameof(Index));
    }
}

/// <summary>Колокольчик в меню с числом непрочитанных уведомлений.</summary>
public class NotificationBellViewComponent(AppDbContext db) : ViewComponent
{
    public async Task<IViewComponentResult> InvokeAsync() =>
        View(await db.Notifications.CountAsync(n => n.ReadAt == null));
}
