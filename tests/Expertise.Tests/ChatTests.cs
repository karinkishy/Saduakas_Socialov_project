using System.Text;
using Expertise.Domain.Chat;
using Expertise.Domain.Common;
using Expertise.Domain.Projects;
using Expertise.Infrastructure.Chat;
using Expertise.Infrastructure.Files;
using Expertise.Infrastructure.Identity;
using Expertise.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Expertise.Tests;

internal static class ChatTestFiles
{
    public static UploadedFile Bytes(string name, byte[] bytes) => new(name, bytes.Length, () => new MemoryStream(bytes));
    public static UploadedFile Text(string name, string text) => Bytes(name, Encoding.UTF8.GetBytes(text));

    public static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13];
    public static readonly byte[] Gif = "GIF89a\u0001\u0000\u0001\u0000"u8.ToArray();
    public static readonly byte[] Mp4 = [0, 0, 0, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'m', (byte)'p', (byte)'4', (byte)'2'];
    public static readonly byte[] Pdf = "%PDF-1.7 test"u8.ToArray();
}

public class ChatFilesTests
{
    private readonly IAntivirusScanner _av = new EicarStubScanner();

    [Theory]
    [InlineData("photo.png", AttachmentKind.Image)]
    [InlineData("funny.GIF", AttachmentKind.Gif)]
    [InlineData("screen.mp4", AttachmentKind.Video)]
    [InlineData("act.pdf", AttachmentKind.File)]
    public async Task Accepts_photo_gif_video_and_documents(string name, AttachmentKind kind)
    {
        var bytes = Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".png" => ChatTestFiles.Png, ".gif" => ChatTestFiles.Gif, ".mp4" => ChatTestFiles.Mp4, _ => ChatTestFiles.Pdf
        };
        var (k, _) = await ChatFiles.CheckAsync(ChatTestFiles.Bytes(name, bytes), _av);
        Assert.Equal(kind, k);
    }

    [Theory]
    [InlineData("page.svg", "<svg onload=alert(1)>")]         // SVG может содержать скрипт
    [InlineData("page.html", "<script>alert(1)</script>")]
    [InlineData("run.exe", "MZ")]
    [InlineData("fake.png", "<script>alert(1)</script>")]    // расширение не совпадает с содержимым
    [InlineData("fake.mp4", "%PDF-1.4")]
    [InlineData("note.txt", "X5O EICAR-STANDARD-ANTIVIRUS-TEST-FILE")]
    public async Task Rejects_dangerous_mismatched_or_infected_files(string name, string content)
    {
        await Assert.ThrowsAsync<DomainException>(() => ChatFiles.CheckAsync(ChatTestFiles.Text(name, content), _av));
    }

    [Fact]
    public async Task Rejects_too_large_image()
    {
        var big = new UploadedFile("big.png", 16L * 1024 * 1024, () => new MemoryStream(ChatTestFiles.Png));
        var ex = await Assert.ThrowsAsync<DomainException>(() => ChatFiles.CheckAsync(big, _av));
        Assert.Contains("15 МБ", ex.Message);
    }

    [Fact]
    public void Safe_file_name_strips_path()
    {
        Assert.Equal("passwd", ChatFiles.SafeFileName("../../etc/passwd"));
    }
}

public class ProjectChatTests
{
    private static async Task<Project> AddProjectAsync(IdentityWorld w)
    {
        await using var sys = w.System();
        var db = sys.GetRequiredService<AppDbContext>();
        var p = new Project
        {
            RegistrationNumber = "КВЭ-1", Name = "Школа", ObjectAddress = "Астана",
            ExpertOrganizationId = w.Alfa.Id, CustomerOrganizationId = w.Customer.Id
        };
        db.Projects.Add(p);
        await db.SaveChangesAsync();
        return p;
    }

    private static async Task SendAsync(IdentityWorld w, string user, Guid projectId, string? text, params UploadedFile[] files)
    {
        await using var sp = w.As(user);
        var chat = sp.GetRequiredService<ChatService>();
        var (project, _) = await chat.ProjectChatAsync(projectId);
        var c = await chat.GetOrCreateProjectChatAsync(project!);
        await chat.PostAsync(c, text, files);
        await chat.SaveAsync();
    }

    [Fact]
    public async Task Customer_and_expert_org_talk_and_see_attachments()
    {
        await using var w = await IdentityWorld.CreateAsync();
        var p = await AddProjectAsync(w);

        await SendAsync(w, "customer", p.Id, "Когда будут замечания?", ChatTestFiles.Bytes("смета.pdf", ChatTestFiles.Pdf));
        await SendAsync(w, "lead", p.Id, "Через два дня", ChatTestFiles.Bytes("схема.png", ChatTestFiles.Png),
            ChatTestFiles.Bytes("видео.mp4", ChatTestFiles.Mp4), ChatTestFiles.Bytes("ок.gif", ChatTestFiles.Gif));

        await using var sp = w.As("customer");
        var chat = sp.GetRequiredService<ChatService>();
        var (_, conversation) = await chat.ProjectChatAsync(p.Id);
        var messages = await chat.MessagesAsync(conversation!.Id, null);
        Assert.Equal(2, messages.Count);
        Assert.Equal([AttachmentKind.Image, AttachmentKind.Video, AttachmentKind.Gif], messages[1].Attachments.Select(a => a.Kind));
        Assert.Equal("Альфа", messages[1].AuthorOrganization);

        // Ответ эксперта для заказчика — непрочитанный.
        Assert.Equal(1, await chat.UnreadConversationCountAsync());
        await chat.MarkReadAsync(conversation.Id);
        await chat.SaveAsync();
        Assert.Equal(0, await chat.UnreadConversationCountAsync());
    }

    [Fact]
    public async Task Other_organizations_and_support_do_not_see_project_chat()
    {
        await using var w = await IdentityWorld.CreateAsync();
        var p = await AddProjectAsync(w);
        await SendAsync(w, "customer", p.Id, "Конфиденциально", ChatTestFiles.Bytes("план.pdf", ChatTestFiles.Pdf));

        foreach (var outsider in new[] { "betaExpert", "support", "palata" })
        {
            await using var sp = w.As(outsider);
            var db = sp.GetRequiredService<AppDbContext>();
            Assert.Empty(await db.Conversations.ToListAsync());
            Assert.Empty(await db.ChatMessages.ToListAsync());
            Assert.Empty(await db.ChatAttachments.ToListAsync()); // файл по прямой ссылке тоже не отдаётся
        }
    }

    [Fact]
    public async Task Expert_org_staff_without_writer_role_cannot_post()
    {
        await using var w = await IdentityWorld.CreateAsync();
        var p = await AddProjectAsync(w);
        await using (var sys = w.System())
        {
            var users = sys.GetRequiredService<UserManager<AppUser>>();
            var auditor = new AppUser { UserName = "aud@test", Email = "aud@test", FullName = "Аудитор", OrganizationId = w.Alfa.Id };
            await users.CreateAsync(auditor, "Demo123!");
            await users.AddToRoleAsync(auditor, Roles.Auditor);
            w.Users["auditor"] = auditor;
        }
        await SendAsync(w, "customer", p.Id, "Здравствуйте");

        await using var sp = w.As("auditor");
        var chat = sp.GetRequiredService<ChatService>();
        var (project, conversation) = await chat.ProjectChatAsync(p.Id);
        Assert.NotNull(conversation);                // читать может
        Assert.False(chat.CanWriteToProject(project!));
        await Assert.ThrowsAsync<DomainException>(() => chat.PostAsync(conversation!, "Привет", []));
    }

    [Fact]
    public async Task Empty_message_and_too_many_files_are_rejected()
    {
        await using var w = await IdentityWorld.CreateAsync();
        var p = await AddProjectAsync(w);
        await Assert.ThrowsAsync<DomainException>(() => SendAsync(w, "customer", p.Id, "   "));
        var six = Enumerable.Range(1, 6).Select(i => ChatTestFiles.Bytes($"{i}.png", ChatTestFiles.Png)).ToArray();
        await Assert.ThrowsAsync<DomainException>(() => SendAsync(w, "customer", p.Id, "много", six));
    }
}

public class SupportTests
{
    private static async Task<Guid> CreateTicketAsync(IdentityWorld w, string user, string subject = "Не загружается PDF")
    {
        await using var sp = w.As(user);
        var chat = sp.GetRequiredService<ChatService>();
        var t = await chat.CreateTicketAsync(subject, SupportCategory.Files, "Ошибка при загрузке",
            [ChatTestFiles.Bytes("скриншот.png", ChatTestFiles.Png), ChatTestFiles.Bytes("запись.mp4", ChatTestFiles.Mp4)]);
        await chat.SaveAsync();
        return t.Id;
    }

    [Fact]
    public async Task Ticket_is_visible_to_author_and_support_only()
    {
        await using var w = await IdentityWorld.CreateAsync();
        var id = await CreateTicketAsync(w, "expert");

        async Task<int> Visible(string user)
        {
            await using var sp = w.As(user);
            return await sp.GetRequiredService<AppDbContext>().Conversations.CountAsync(c => c.Id == id);
        }
        Assert.Equal(1, await Visible("expert"));
        Assert.Equal(1, await Visible("support"));
        Assert.Equal(0, await Visible("lead"));     // коллега из той же организации не видит
        Assert.Equal(0, await Visible("admin"));
        Assert.Equal(0, await Visible("customer"));
        Assert.Equal(0, await Visible("palata"));
    }

    [Fact]
    public async Task Support_is_notified_and_reply_moves_ticket_to_work()
    {
        await using var w = await IdentityWorld.CreateAsync();
        var id = await CreateTicketAsync(w, "customer");

        await using (var sys = w.System())
        {
            var db = sys.GetRequiredService<AppDbContext>();
            var n = await db.Notifications.IgnoreQueryFilters().SingleAsync();
            Assert.Equal(w.Users["support"].Id, n.UserId);
            var t = await db.Conversations.IgnoreQueryFilters().SingleAsync();
            Assert.Equal("ТП-00001", t.Number);
            Assert.Equal(SupportStatus.New, t.Status);
        }

        await using (var sp = w.As("support"))
        {
            var chat = sp.GetRequiredService<ChatService>();
            var t = await chat.FindTicketAsync(id);
            await chat.PostAsync(t, "Пришлите, пожалуйста, сам файл", [ChatTestFiles.Bytes("инструкция.gif", ChatTestFiles.Gif)]);
            await chat.SaveAsync();
            Assert.Equal(SupportStatus.InProgress, t.Status);
            Assert.Equal(w.Users["support"].Id, t.AssigneeUserId);
        }

        await using (var sp = w.As("customer"))
        {
            var db = sp.GetRequiredService<AppDbContext>();
            Assert.Contains(await db.Notifications.ToListAsync(), n => n.Title.Contains("Ответ техподдержки"));
        }
    }

    [Fact]
    public async Task Status_flow_resolve_reopen_by_reply_and_close()
    {
        await using var w = await IdentityWorld.CreateAsync();
        var id = await CreateTicketAsync(w, "expert");

        await using (var sp = w.As("support"))
        {
            var chat = sp.GetRequiredService<ChatService>();
            var t = await chat.FindTicketAsync(id);
            await chat.TakeAsync(t);
            await chat.ChangeStatusAsync(t, SupportStatus.Resolved);
            await chat.SaveAsync();
        }
        await using (var sp = w.As("expert"))
        {
            var chat = sp.GetRequiredService<ChatService>();
            var t = await chat.FindTicketAsync(id);
            // Автор не может сам поставить «Решено», но ответом возвращает обращение в работу.
            await Assert.ThrowsAsync<DomainException>(() => chat.ChangeStatusAsync(t, SupportStatus.Resolved));
            await chat.PostAsync(t, "Не помогло", []);
            Assert.Equal(SupportStatus.InProgress, t.Status);
            await chat.ChangeStatusAsync(t, SupportStatus.Closed);
            await chat.SaveAsync();
            await Assert.ThrowsAsync<DomainException>(() => chat.PostAsync(t, "Ещё вопрос", []));
        }
    }

    [Fact]
    public async Task Support_sees_requester_info_and_can_lift_temporary_lock_only()
    {
        await using var w = await IdentityWorld.CreateAsync();
        var id = await CreateTicketAsync(w, "expert");
        await using (var sys = w.System())
        {
            var users = sys.GetRequiredService<UserManager<AppUser>>();
            var u = await users.FindByIdAsync(w.Users["expert"].Id.ToString());
            await users.SetLockoutEndDateAsync(u!, DateTimeOffset.UtcNow.AddMinutes(10));
        }

        await using (var sp = w.As("support"))
        {
            var chat = sp.GetRequiredService<ChatService>();
            var t = await chat.FindTicketAsync(id);
            var info = await chat.RequesterInfoAsync(t);
            Assert.Equal("Альфа", info.Organization);
            Assert.NotNull(info.TemporaryLockUntil);
            Assert.False(info.BlockedByAdmin);
            await chat.UnlockRequesterAsync(t);
        }

        await using (var sys = w.System())
        {
            var users = sys.GetRequiredService<UserManager<AppUser>>();
            var u = await users.FindByIdAsync(w.Users["expert"].Id.ToString());
            Assert.False(await users.IsLockedOutAsync(u!));
            // Блокировку администратором поддержка не снимает.
            await users.SetLockoutEndDateAsync(u!, DateTimeOffset.MaxValue);
        }
        await using (var sp = w.As("support"))
        {
            var chat = sp.GetRequiredService<ChatService>();
            var t = await chat.FindTicketAsync(id);
            var ex = await Assert.ThrowsAsync<DomainException>(() => chat.UnlockRequesterAsync(t));
            Assert.Contains("администратор", ex.Message);
        }
    }

    [Fact]
    public async Task Regular_user_cannot_use_support_tools()
    {
        await using var w = await IdentityWorld.CreateAsync();
        var id = await CreateTicketAsync(w, "expert");
        await using var sp = w.As("expert");
        var chat = sp.GetRequiredService<ChatService>();
        var t = await chat.FindTicketAsync(id);
        await Assert.ThrowsAsync<DomainException>(() => chat.RequesterInfoAsync(t));
        await Assert.ThrowsAsync<DomainException>(() => chat.UnlockRequesterAsync(t));
        await Assert.ThrowsAsync<DomainException>(() => chat.TakeAsync(t));
    }
}
