using Expertise.Domain.Chat;
using Expertise.Domain.Common;
using Expertise.Domain.Projects;
using Expertise.Infrastructure.Files;
using Expertise.Infrastructure.Identity;
using Expertise.Infrastructure.Notifications;
using Expertise.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Expertise.Infrastructure.Chat;

public record ChatListRow(Guid ConversationId, string Title, string Subtitle, string? LastPreview, DateTime LastMessageAt,
    int Unread, Guid? ProjectId, SupportStatus? Status);

public record TicketRow(Guid Id, string Number, string Subject, SupportCategory Category, SupportStatus Status,
    string RequesterName, string RequesterOrganization, string? AssigneeName, DateTime CreatedAt, DateTime LastMessageAt, int Unread);

public enum TicketScope { Mine, New, AssignedToMe, Open, Closed }

public record AuthEventRow(DateTime Timestamp, string Action, string? Details);

/// <summary>Сведения об авторе обращения — специалист поддержки видит их рядом с перепиской.</summary>
public record RequesterInfo(Guid UserId, string FullName, string Email, string Organization, IReadOnlyList<string> Roles,
    bool HasEds, bool MustChangePassword, bool PendingApproval, bool BlockedByAdmin, DateTimeOffset? TemporaryLockUntil,
    int FailedAttempts, IReadOnlyList<AuthEventRow> RecentAuthEvents);

/// <summary>
/// Переписка: чаты по проектам и обращения в техподдержку. Доступ к данным ограничивают
/// глобальные фильтры AppDbContext; право писать проверяется здесь.
/// </summary>
public class ChatService(
    AppDbContext db,
    IFileStorage storage,
    IAntivirusScanner antivirus,
    UserManager<AppUser> users,
    ICurrentUser currentUser,
    Notifier notify,
    TimeProvider clock)
{
    private static readonly string[] ExpertWriters = [Roles.OrgAdmin, Roles.GroupLead, Roles.Expert, Roles.Signer];
    private static readonly DateTimeOffset BlockedThreshold = DateTimeOffset.UtcNow.AddYears(50);

    private Guid Me => currentUser.UserId ?? throw new DomainException("Нужно войти в систему.");
    public bool IsAgent => currentUser.IsInRole(Roles.Support);
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public static string TicketLink(Guid id) => $"/Support/Ticket/{id}";
    public static string ProjectChatLink(Guid projectId) => $"/Chat/Project/{projectId}";

    // ================= Общее =================

    public Task<Conversation?> FindAsync(Guid conversationId, CancellationToken ct = default) =>
        db.Conversations.Include(c => c.Project).FirstOrDefaultAsync(c => c.Id == conversationId, ct);

    public bool CanPost(Conversation c)
    {
        if (c.IsSupport)
            return !c.IsClosed && (c.CreatedByUserId == currentUser.UserId || IsAgent);
        var org = currentUser.OrganizationId;
        return (org == c.CustomerOrganizationId && currentUser.IsInRole(Roles.Customer)) ||
               (org == c.ExpertOrganizationId && ExpertWriters.Any(currentUser.IsInRole));
    }

    /// <summary>
    /// Сообщение с вложениями. Каждый файл проверяется и кладётся в хранилище, затем сообщение
    /// добавляется в контекст; сохраняет вызывающий — вместе с записью аудита.
    /// </summary>
    public async Task<ChatMessage> PostAsync(Conversation c, string? text, IReadOnlyList<UploadedFile> files,
        CancellationToken ct = default)
    {
        if (!CanPost(c))
            throw new DomainException(c.IsClosed ? "Обращение закрыто." : "У вас нет права писать в эту переписку.");
        if (files.Count > Conversation.MaxAttachments)
            throw new DomainException($"К одному сообщению можно прикрепить не больше {Conversation.MaxAttachments} файлов.");
        if (files.Sum(f => f.Length) > ChatFiles.MaxMessageBytes)
            throw new DomainException("Слишком большой общий объём вложений (больше 200 МБ). Отправьте файлы несколькими сообщениями.");

        // Сначала проверяем все файлы, чтобы не сохранить половину сообщения.
        var checkedFiles = new List<(UploadedFile File, AttachmentKind Kind, string ContentType)>();
        foreach (var f in files)
        {
            var (kind, type) = await ChatFiles.CheckAsync(f, antivirus, ct);
            checkedFiles.Add((f, kind, type));
        }

        var attachments = new List<ChatAttachment>();
        foreach (var (file, kind, type) in checkedFiles)
        {
            await using var s = file.OpenRead();
            var stored = await storage.SaveAsync(s, ct);
            attachments.Add(new ChatAttachment
            {
                FileName = ChatFiles.SafeFileName(file.FileName),
                ContentType = type,
                Kind = kind,
                SizeBytes = stored.SizeBytes,
                Sha256 = stored.Sha256,
                StoragePath = stored.StoragePath
            });
        }

        var message = c.Post(await AuthorAsync(ct), text, attachments, Now);
        db.ChatMessages.Add(message);
        await MarkReadAsync(c.Id, ct);

        if (c.IsSupport)
            await NotifyAboutSupportMessageAsync(c, message, ct);
        return message;
    }

    public async Task<List<ChatMessage>> MessagesAsync(Guid conversationId, DateTime? after, CancellationToken ct = default)
    {
        var q = db.ChatMessages.Include(m => m.Attachments).Where(m => m.ConversationId == conversationId);
        if (after is { } a)
            return await q.Where(m => m.CreatedAt > a).OrderBy(m => m.CreatedAt).AsNoTracking().ToListAsync(ct);

        // Первый показ — последние 200 сообщений.
        var last = await q.OrderByDescending(m => m.CreatedAt).Take(200).AsNoTracking().ToListAsync(ct);
        last.Reverse();
        return last;
    }

    public Task SaveAsync(CancellationToken ct = default) => db.SaveChangesAsync(ct);

    public async Task MarkReadAsync(Guid conversationId, CancellationToken ct = default)
    {
        var mark = await db.ChatReadMarks.FirstOrDefaultAsync(r => r.ConversationId == conversationId, ct);
        if (mark is null)
            db.ChatReadMarks.Add(new ChatReadMark { ConversationId = conversationId, UserId = Me, LastReadAt = Now });
        else
            mark.LastReadAt = Now;
    }

    /// <summary>Непрочитанные сообщения по каждой переписке (чужие сообщения после отметки «прочитано»).</summary>
    public async Task<Dictionary<Guid, int>> UnreadAsync(IReadOnlyCollection<Guid>? conversationIds = null, CancellationToken ct = default)
    {
        var me = Me;
        var marks = await db.ChatReadMarks.ToDictionaryAsync(r => r.ConversationId, r => r.LastReadAt, ct);
        var q = db.ChatMessages.Where(m => m.AuthorUserId == null || m.AuthorUserId != me);
        if (conversationIds is not null)
            q = q.Where(m => conversationIds.Contains(m.ConversationId));
        var messages = await q.Select(m => new { m.ConversationId, m.CreatedAt }).ToListAsync(ct);
        return messages
            .Where(m => !marks.TryGetValue(m.ConversationId, out var read) || m.CreatedAt > read)
            .GroupBy(m => m.ConversationId)
            .ToDictionary(g => g.Key, g => g.Count());
    }

    /// <summary>Для значка в меню: сколько переписок с непрочитанными сообщениями.</summary>
    public async Task<int> UnreadConversationCountAsync(CancellationToken ct = default) =>
        currentUser.UserId is null ? 0 : (await UnreadAsync(null, ct)).Count;

    public Task<ChatAttachment?> FindAttachmentAsync(Guid id, CancellationToken ct = default) =>
        db.ChatAttachments.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct);

    public Stream OpenAttachment(ChatAttachment a) => storage.OpenRead(a.StoragePath);

    public async Task<List<ChatListRow>> ListAsync(ConversationKind kind, CancellationToken ct = default)
    {
        var myOrg = currentUser.OrganizationId;
        var rows = await db.Conversations.Where(c => kind == ConversationKind.Support
                ? c.Kind == ConversationKind.Support && c.CreatedByUserId == currentUser.UserId
                : c.Kind == ConversationKind.Project)
            .OrderByDescending(c => c.LastMessageAt)
            .Select(c => new
            {
                c.Id, c.Subject, c.Number, c.ProjectId, c.Status, c.LastMessageAt,
                Other = c.Project == null ? null
                    : c.Project.CustomerOrganizationId == myOrg ? c.Project.ExpertOrganization!.Name : c.Project.CustomerOrganization!.Name,
                Last = c.Messages.OrderByDescending(m => m.CreatedAt)
                    .Select(m => new { m.Text, m.AuthorName, m.IsSystem, Files = m.Attachments.Count }).FirstOrDefault()
            })
            .ToListAsync(ct);

        var unread = await UnreadAsync(rows.Select(r => r.Id).ToList(), ct);
        return rows.Select(r => new ChatListRow(
            r.Id,
            r.Number is null ? r.Subject : $"{r.Number} · {r.Subject}",
            r.Other ?? "Техподдержка",
            r.Last is null ? null : r.Last.IsSystem ? r.Last.Text : $"{r.Last.AuthorName}: " + (r.Last.Text ?? $"📎 вложений: {r.Last.Files}"),
            r.LastMessageAt,
            unread.GetValueOrDefault(r.Id),
            r.ProjectId,
            r.Status)).ToList();
    }

    private async Task<ChatAuthor> AuthorAsync(CancellationToken ct)
    {
        var orgName = await db.Organizations.Where(o => o.Id == currentUser.OrganizationId).Select(o => o.Name).FirstOrDefaultAsync(ct);
        return new ChatAuthor(Me, currentUser.UserName ?? "Пользователь", IsAgent ? "Техподдержка" : orgName, IsAgent);
    }

    // ================= Чат проекта =================

    /// <summary>Проект (если доступен пользователю) и его чат, если он уже начат.</summary>
    public async Task<(Project? Project, Conversation? Chat)> ProjectChatAsync(Guid projectId, CancellationToken ct = default)
    {
        var project = await db.Projects.Include(p => p.CustomerOrganization).Include(p => p.ExpertOrganization)
            .AsNoTracking().FirstOrDefaultAsync(p => p.Id == projectId, ct);
        if (project is null)
            return (null, null);
        var chat = await db.Conversations.FirstOrDefaultAsync(c => c.ProjectId == projectId, ct);
        return (project, chat);
    }

    public bool CanWriteToProject(Project p) =>
        (currentUser.OrganizationId == p.CustomerOrganizationId && currentUser.IsInRole(Roles.Customer)) ||
        (currentUser.OrganizationId == p.ExpertOrganizationId && ExpertWriters.Any(currentUser.IsInRole));

    /// <summary>Чат проекта создаётся при первом сообщении.</summary>
    public async Task<Conversation> GetOrCreateProjectChatAsync(Project project, CancellationToken ct = default)
    {
        var existing = await db.Conversations.FirstOrDefaultAsync(c => c.ProjectId == project.Id, ct);
        if (existing is not null)
            return existing;
        if (!CanWriteToProject(project))
            throw new DomainException("У вас нет права писать в чат этого проекта.");
        var chat = Conversation.ForProject(project, Me, Now);
        db.Conversations.Add(chat);
        try
        {
            await db.SaveChangesAsync(ct);
            return chat;
        }
        catch (DbUpdateException)
        {
            // Чат одновременно создал собеседник — берём его.
            db.Entry(chat).State = EntityState.Detached;
            return await db.Conversations.FirstAsync(c => c.ProjectId == project.Id, ct);
        }
    }

    // ================= Техподдержка =================

    public async Task<Conversation> CreateTicketAsync(string? subject, SupportCategory category, string? text,
        IReadOnlyList<UploadedFile> files, CancellationToken ct = default)
    {
        if (IsAgent)
            throw new DomainException("Специалист поддержки не создаёт обращения от своего имени.");
        if (string.IsNullOrWhiteSpace(text) && files.Count == 0)
            throw new DomainException("Опишите проблему: что делали, что ожидали и что получилось.");

        var count = await db.Conversations.IgnoreQueryFilters().CountAsync(c => c.Kind == ConversationKind.Support, ct);
        var ticket = Conversation.ForSupport($"ТП-{count + 1:D5}", subject ?? "", category, Me,
            currentUser.OrganizationId ?? throw new DomainException("Не определена организация."), Now);
        db.Conversations.Add(ticket);
        await PostAsync(ticket, text, files, ct);

        var agents = await AgentIdsAsync(ct);
        notify.ToUsers(agents.Select(a => (Guid?)a), $"Новое обращение {ticket.Number}",
            $"{currentUser.UserName}: {ticket.Subject}", TicketLink(ticket.Id));
        return ticket;
    }

    public async Task<List<TicketRow>> ListTicketsAsync(TicketScope scope, CancellationToken ct = default)
    {
        var q = db.Conversations.Where(c => c.Kind == ConversationKind.Support);
        var me = Me;
        q = scope switch
        {
            TicketScope.Mine => q.Where(c => c.CreatedByUserId == me),
            TicketScope.New => q.Where(c => c.Status == SupportStatus.New),
            TicketScope.AssignedToMe => q.Where(c => c.AssigneeUserId == me && c.Status != SupportStatus.Closed),
            TicketScope.Open => q.Where(c => c.Status != SupportStatus.Closed),
            TicketScope.Closed => q.Where(c => c.Status == SupportStatus.Closed),
            _ => q
        };
        if (!IsAgent)
            q = q.Where(c => c.CreatedByUserId == me);

        var rows = await (from c in q
                          join u in db.Users on c.CreatedByUserId equals u.Id
                          join o in db.Organizations on u.OrganizationId equals o.Id
                          join a in db.Users on c.AssigneeUserId equals a.Id into assignees
                          from a in assignees.DefaultIfEmpty()
                          orderby c.LastMessageAt descending
                          select new { c, Requester = u.FullName, Org = o.Name, Assignee = a == null ? null : a.FullName })
            .ToListAsync(ct);
        var unread = await UnreadAsync(rows.Select(r => r.c.Id).ToList(), ct);
        return rows.Select(r => new TicketRow(r.c.Id, r.c.Number!, r.c.Subject, r.c.Category!.Value, r.c.Status!.Value,
            r.Requester, r.Org, r.Assignee, r.c.CreatedAt, r.c.LastMessageAt, unread.GetValueOrDefault(r.c.Id))).ToList();
    }

    public async Task<Conversation> FindTicketAsync(Guid id, CancellationToken ct = default) =>
        await db.Conversations.FirstOrDefaultAsync(c => c.Id == id && c.Kind == ConversationKind.Support, ct)
        ?? throw new DomainException("Обращение не найдено.");

    public async Task TakeAsync(Conversation ticket, CancellationToken ct = default)
    {
        EnsureAgent();
        ticket.Assign(Me);
        notify.ToUser(ticket.CreatedByUserId, $"Обращение {ticket.Number} взято в работу",
            $"Специалист: {currentUser.UserName}", TicketLink(ticket.Id));
        await Task.CompletedTask;
    }

    /// <summary>Специалист меняет любой статус; автор может только закрыть своё обращение.</summary>
    public Task ChangeStatusAsync(Conversation ticket, SupportStatus status, CancellationToken ct = default)
    {
        var isRequester = ticket.CreatedByUserId == currentUser.UserId;
        if (!IsAgent && !(isRequester && status == SupportStatus.Closed))
            throw new DomainException("Изменить статус обращения может специалист поддержки.");

        var note = ticket.ChangeStatus(status, currentUser.UserName ?? "Пользователь", Now);
        db.ChatMessages.Add(note);
        if (IsAgent)
            notify.ToUser(ticket.CreatedByUserId, $"Обращение {ticket.Number}: {StatusName(status)}", ticket.Subject, TicketLink(ticket.Id));
        else if (ticket.AssigneeUserId is { } assignee)
            notify.ToUser(assignee, $"Автор закрыл обращение {ticket.Number}", ticket.Subject, TicketLink(ticket.Id));
        return Task.CompletedTask;
    }

    /// <summary>Сведения для специалиста: учётная запись автора и его последние входы.</summary>
    public async Task<RequesterInfo> RequesterInfoAsync(Conversation ticket, CancellationToken ct = default)
    {
        EnsureAgent();
        var user = await db.Users.FirstAsync(u => u.Id == ticket.CreatedByUserId, ct);
        var org = await db.Organizations.Where(o => o.Id == user.OrganizationId).Select(o => o.Name).FirstAsync(ct);
        var roles = (await users.GetRolesAsync(user)).Select(Roles.DisplayName).ToList();
        // Журнал аудита разделён по организациям; поддержке показываем только события входа этого пользователя.
        var events = await db.AuditEvents.IgnoreQueryFilters()
            .Where(e => e.UserId == user.Id && e.Action.StartsWith("Auth."))
            .OrderByDescending(e => e.Id).Take(10)
            .Select(e => new AuthEventRow(e.Timestamp, e.Action, e.Details)).ToListAsync(ct);

        var now = clock.GetUtcNow();
        var blocked = user.LockoutEnd > BlockedThreshold;
        return new RequesterInfo(user.Id, user.FullName, user.Email ?? "", org, roles, user.Iin is not null,
            user.MustChangePassword, user.PendingApproval, blocked,
            !blocked && user.LockoutEnd > now ? user.LockoutEnd : null, user.AccessFailedCount, events);
    }

    /// <summary>
    /// Снять временную блокировку после неверных паролей. Блокировку администратором организации
    /// поддержка не снимает — это решение организации.
    /// </summary>
    public async Task<AppUser> UnlockRequesterAsync(Conversation ticket, CancellationToken ct = default)
    {
        EnsureAgent();
        var user = await users.FindByIdAsync(ticket.CreatedByUserId.ToString())
                   ?? throw new DomainException("Пользователь не найден.");
        if (user.LockoutEnd > BlockedThreshold)
            throw new DomainException("Учётную запись заблокировал администратор организации — снять блокировку может только он.");
        if (!(user.LockoutEnd > clock.GetUtcNow()))
            throw new DomainException("Учётная запись не заблокирована.");
        await users.SetLockoutEndDateAsync(user, null);
        await users.ResetAccessFailedCountAsync(user);
        return user;
    }

    private async Task NotifyAboutSupportMessageAsync(Conversation c, ChatMessage message, CancellationToken ct)
    {
        if (db.Entry(c).State == EntityState.Added)
            return; // первое сообщение нового обращения — специалистов уведомляет CreateTicketAsync
        if (message.AuthorIsSupport)
            notify.ToUser(c.CreatedByUserId, $"Ответ техподдержки по обращению {c.Number}", Preview(message), TicketLink(c.Id));
        else if (c.AssigneeUserId is { } assignee)
            notify.ToUser(assignee, $"Новое сообщение в обращении {c.Number}", Preview(message), TicketLink(c.Id));
        else
            notify.ToUsers((await AgentIdsAsync(ct)).Select(a => (Guid?)a), $"Новое сообщение в обращении {c.Number}",
                Preview(message), TicketLink(c.Id));
    }

    private static string Preview(ChatMessage m) =>
        m.Text is { } t ? (t.Length > 200 ? t[..200] + "…" : t) : $"📎 вложений: {m.Attachments.Count}";

    private async Task<List<Guid>> AgentIdsAsync(CancellationToken ct) =>
        await (from u in db.Users
               join ur in db.UserRoles on u.Id equals ur.UserId
               join r in db.Roles on ur.RoleId equals r.Id
               where r.Name == Roles.Support && !u.PendingApproval && (u.LockoutEnd == null || u.LockoutEnd < BlockedThreshold)
               select u.Id).Distinct().ToListAsync(ct);

    private void EnsureAgent()
    {
        if (!IsAgent)
            throw new DomainException("Действие доступно специалисту техподдержки.");
    }

    private static string StatusName(SupportStatus s) => s switch
    {
        SupportStatus.New => "новое",
        SupportStatus.InProgress => "в работе",
        SupportStatus.Resolved => "решено",
        _ => "закрыто"
    };
}
