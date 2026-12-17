using Expertise.Domain.Chat;
using Expertise.Domain.Common;
using Expertise.Infrastructure.Audit;
using Expertise.Infrastructure.Chat;
using Expertise.Web.Models;
using Microsoft.AspNetCore.Mvc;

namespace Expertise.Web.Controllers;

/// <summary>
/// Переписка: чат по проекту и общие действия для любого чата (отправка, новые сообщения, вложения).
/// Доступ к перепискам и файлам ограничивают фильтры AppDbContext — чужой чат «не существует».
/// </summary>
public class ChatController(ChatService chat, IAuditService audit, ICurrentUser currentUser) : Controller
{
    private const long MaxRequest = ChatFiles.MaxMessageBytes + 20 * 1024 * 1024;

    /// <summary>Список переписок пользователя: чаты по проектам и обращения в поддержку.</summary>
    public async Task<IActionResult> Index()
    {
        if (chat.IsAgent)
            return RedirectToAction("Index", "Support");
        return View(new ChatListViewModel(
            await chat.ListAsync(ConversationKind.Project),
            await chat.ListAsync(ConversationKind.Support)));
    }

    /// <summary>Чат по проекту между заказчиком и экспертной организацией.</summary>
    public async Task<IActionResult> Project(Guid id)
    {
        var (project, conversation) = await chat.ProjectChatAsync(id);
        if (project is null)
            return NotFound();

        var messages = conversation is null ? [] : await chat.MessagesAsync(conversation.Id, null);
        if (conversation is not null)
        {
            await chat.MarkReadAsync(conversation.Id);
            await chat.SaveAsync();
        }

        return View(new ProjectChatViewModel(project, new ChatPanelViewModel(
            conversation?.Id, project.Id, messages, chat.CanWriteToProject(project), currentUser.UserId!.Value,
            project.CustomerOrganizationId == currentUser.OrganizationId
                ? $"Напишите экспертной организации «{project.ExpertOrganization?.Name}»."
                : $"Напишите заказчику «{project.CustomerOrganization?.Name}».")));
    }

    [HttpPost, ValidateAntiForgeryToken]
    [RequestSizeLimit(MaxRequest), RequestFormLimits(MultipartBodyLengthLimit = MaxRequest)]
    public async Task<IActionResult> Send(Guid? conversationId, Guid? projectId, string? text, List<IFormFile>? files)
    {
        try
        {
            Conversation? conversation;
            if (conversationId is { } cid)
                conversation = await chat.FindAsync(cid);
            else if (projectId is { } pid && (await chat.ProjectChatAsync(pid)) is { Project: { } project } found)
                conversation = found.Chat ?? await chat.GetOrCreateProjectChatAsync(project);
            else
                conversation = null;
            if (conversation is null)
                return NotFound();

            var uploads = (files ?? []).Where(f => f.Length > 0 || f.FileName != "")
                .Select(f => new UploadedFile(f.FileName, f.Length, f.OpenReadStream)).ToList();
            var message = await chat.PostAsync(conversation, text, uploads);
            // Текст сообщения в журнал не пишем — только факт и число вложений.
            await audit.RecordAsync("Chat.Message", nameof(Conversation), conversation.Id.ToString(),
                $"{(conversation.IsSupport ? conversation.Number : "чат проекта")}; вложений: {message.Attachments.Count}");
            return Json(new { ok = true, conversationId = conversation.Id });
        }
        catch (DomainException ex)
        {
            return Json(new { ok = false, error = ex.Message });
        }
    }

    /// <summary>Новые сообщения после отметки времени (опрос раз в несколько секунд).</summary>
    [HttpGet]
    public async Task<IActionResult> Messages(Guid conversationId, long? after)
    {
        if (await chat.FindAsync(conversationId) is not { } conversation)
            return NotFound();
        var messages = await chat.MessagesAsync(conversation.Id,
            after is > 0 ? new DateTime(after.Value, DateTimeKind.Utc) : null);
        if (messages.Count > 0)
        {
            await chat.MarkReadAsync(conversation.Id);
            await chat.SaveAsync();
        }
        Response.Headers.CacheControl = "no-store";
        return PartialView("_ChatMessages", new ChatMessagesViewModel(messages, currentUser.UserId!.Value));
    }

    /// <summary>
    /// Вложение. Фото, GIF и видео показываются прямо в чате (видео — с перемоткой),
    /// документы скачиваются. Тип отдаём тот, что определил сервер при загрузке.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Attachment(Guid id, bool download = false)
    {
        if (await chat.FindAttachmentAsync(id) is not { } a)
            return NotFound();

        var inline = !download && a.Kind != AttachmentKind.File;
        if (!inline)
            await audit.RecordAsync("Chat.AttachmentDownload", nameof(ChatAttachment), a.Id.ToString(), a.FileName);

        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.ContentSecurityPolicy = "default-src 'none'; img-src 'self'; media-src 'self'; sandbox";
        Response.Headers.CacheControl = "private, max-age=3600";
        return File(chat.OpenAttachment(a), a.ContentType, inline ? null : a.FileName, enableRangeProcessing: true);
    }
}
