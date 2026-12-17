using Expertise.Domain.Chat;
using Expertise.Domain.Common;
using Expertise.Infrastructure.Audit;
using Expertise.Infrastructure.Chat;
using Expertise.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Expertise.Web.Controllers;

/// <summary>
/// Техническая поддержка. Пользователь создаёт обращение и переписывается со специалистом;
/// специалист (роль «Специалист техподдержки») видит очередь всех обращений и сведения
/// об учётной записи автора, но не видит проекты и чаты организаций.
/// </summary>
public class SupportController(ChatService chat, IAuditService audit, ICurrentUser currentUser) : Controller
{
    private const long MaxRequest = ChatFiles.MaxMessageBytes + 20 * 1024 * 1024;

    public async Task<IActionResult> Index(TicketScope? scope)
    {
        var effective = chat.IsAgent ? scope ?? TicketScope.Open : TicketScope.Mine;
        return View(new SupportListViewModel(effective, await chat.ListTicketsAsync(effective), chat.IsAgent));
    }

    [HttpGet]
    public IActionResult Create() => chat.IsAgent ? RedirectToAction(nameof(Index)) : View();

    [HttpPost, ValidateAntiForgeryToken]
    [RequestSizeLimit(MaxRequest), RequestFormLimits(MultipartBodyLengthLimit = MaxRequest)]
    public async Task<IActionResult> Create(string? subject, SupportCategory category, string? text, List<IFormFile>? files)
    {
        try
        {
            var uploads = (files ?? []).Where(f => f.Length > 0 || f.FileName != "")
                .Select(f => new UploadedFile(f.FileName, f.Length, f.OpenReadStream)).ToList();
            var ticket = await chat.CreateTicketAsync(subject, category, text, uploads);
            await audit.RecordAsync("Support.Create", nameof(Conversation), ticket.Id.ToString(),
                $"{ticket.Number}; {category}; вложений: {uploads.Count}");
            TempData["Success"] = $"Обращение {ticket.Number} отправлено. Ответ придёт в этот чат и в уведомления.";
            return RedirectToAction(nameof(Ticket), new { id = ticket.Id });
        }
        catch (DomainException ex)
        {
            ViewData["Error"] = ex.Message;
            ViewData["Subject"] = subject;
            ViewData["Text"] = text;
            ViewData["Category"] = category;
            return View();
        }
    }

    public async Task<IActionResult> Ticket(Guid id)
    {
        if (await chat.FindAsync(id) is not { IsSupport: true } ticket)
            return NotFound();

        var messages = await chat.MessagesAsync(ticket.Id, null);
        await chat.MarkReadAsync(ticket.Id);
        await chat.SaveAsync();

        var info = chat.IsAgent ? await chat.RequesterInfoAsync(ticket) : null;
        if (chat.IsAgent)
            await audit.RecordAsync("Support.View", nameof(Conversation), ticket.Id.ToString(), ticket.Number);

        return View(new SupportTicketViewModel(ticket, info, chat.IsAgent, new ChatPanelViewModel(
            ticket.Id, null, messages, chat.CanPost(ticket), currentUser.UserId!.Value,
            "Опишите, что происходит. Можно приложить скриншот, видео или файл журнала.",
            // Первый ответ специалиста берёт новое обращение в работу — обновим шапку страницы.
            ReloadAfterSend: chat.IsAgent && ticket.Status == SupportStatus.New)));
    }

    [HttpPost, ValidateAntiForgeryToken]
    [Authorize(Roles = Roles.Support)]
    public Task<IActionResult> Take(Guid id) => OnTicket(id, async t =>
    {
        await chat.TakeAsync(t);
        await audit.RecordAsync("Support.Take", nameof(Conversation), t.Id.ToString(), t.Number);
        TempData["Success"] = "Обращение взято в работу.";
    });

    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Status(Guid id, SupportStatus status) => OnTicket(id, async t =>
    {
        await chat.ChangeStatusAsync(t, status);
        await audit.RecordAsync("Support.Status", nameof(Conversation), t.Id.ToString(), $"{t.Number} → {status}");
        TempData["Success"] = "Статус обращения изменён.";
    });

    [HttpPost, ValidateAntiForgeryToken]
    [Authorize(Roles = Roles.Support)]
    public Task<IActionResult> Unlock(Guid id) => OnTicket(id, async t =>
    {
        var user = await chat.UnlockRequesterAsync(t);
        await audit.RecordAsync("Support.UnlockUser", "User", user.Id.ToString(), $"{t.Number}; {user.Email}");
        TempData["Success"] = "Временная блокировка снята — пользователь может войти.";
    });

    private async Task<IActionResult> OnTicket(Guid id, Func<Conversation, Task> action)
    {
        if (await chat.FindAsync(id) is not { IsSupport: true } ticket)
            return NotFound();
        try
        {
            await action(ticket);
        }
        catch (DomainException ex)
        {
            TempData["Error"] = ex.Message;
        }
        return RedirectToAction(nameof(Ticket), new { id });
    }
}

/// <summary>Значок в меню: сколько переписок с непрочитанными сообщениями.</summary>
public class ChatUnreadViewComponent(ChatService chat) : ViewComponent
{
    public async Task<IViewComponentResult> InvokeAsync() =>
        View(new ChatUnreadViewModel(await chat.UnreadConversationCountAsync(), chat.IsAgent));
}
