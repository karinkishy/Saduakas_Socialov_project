using Expertise.Domain.Cases;
using Expertise.Domain.Common;
using Expertise.Domain.Documents;
using Expertise.Domain.Notifications;
using Expertise.Domain.Organizations;
using Expertise.Domain.Projects;
using Expertise.Domain.Remarks;
using Expertise.Infrastructure.Admin;
using Expertise.Infrastructure.Identity;
using Expertise.Infrastructure.Notifications;
using Expertise.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Expertise.Tests;

/// <summary>Мини-система с настоящими UserManager/RoleManager на InMemory-базе.</summary>
internal sealed class IdentityWorld : IAsyncDisposable
{
    public required ServiceProvider Services { get; init; }
    public required string DbName { get; init; }
    public Organization Chamber { get; } = new() { Name = "Палата", Bin = "000000000001", Type = OrganizationType.Chamber };
    public Organization Alfa { get; } = new() { Name = "Альфа", Bin = "000000000002", Type = OrganizationType.ExpertOrganization };
    public Organization Beta { get; } = new() { Name = "Бета", Bin = "000000000003", Type = OrganizationType.ExpertOrganization };
    public Organization Customer { get; } = new() { Name = "Заказчик", Bin = "000000000004", Type = OrganizationType.Customer };
    public Dictionary<string, AppUser> Users { get; } = [];

    public static async Task<IdentityWorld> CreateAsync()
    {
        var dbName = Guid.NewGuid().ToString();
        var world = new IdentityWorld { DbName = dbName, Services = Build(dbName, new FakeCurrentUser(null)) };

        await using var scope = world.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Organizations.AddRange(world.Chamber, world.Alfa, world.Beta, world.Customer);
        await db.SaveChangesAsync();

        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<AppRole>>();
        foreach (var r in Roles.All)
            await roles.CreateAsync(new AppRole(r));

        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        async Task Add(string key, Organization org, params string[] userRoles)
        {
            var u = new AppUser { UserName = $"{key}@test", Email = $"{key}@test", FullName = key, OrganizationId = org.Id };
            (await users.CreateAsync(u, "Demo123!")).Succeeded.ShouldBe();
            await users.AddToRolesAsync(u, userRoles);
            world.Users[key] = u;
        }
        await Add("palata", world.Chamber, Roles.SystemAdmin);
        await Add("admin", world.Alfa, Roles.OrgAdmin);
        await Add("lead", world.Alfa, Roles.GroupLead);
        await Add("expert", world.Alfa, Roles.Expert);
        await Add("signer", world.Alfa, Roles.Signer);
        await Add("betaExpert", world.Beta, Roles.Expert);
        await Add("customer", world.Customer, Roles.Customer);
        await Add("support", world.Chamber, Roles.Support);
        return world;
    }

    private static ServiceProvider Build(string dbName, ICurrentUser user)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(user);
        services.AddSingleton(TimeProvider.System);
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddIdentityCore<AppUser>(o => o.User.RequireUniqueEmail = true)
            .AddRoles<AppRole>()
            .AddEntityFrameworkStores<AppDbContext>()
            .AddErrorDescriber<RussianIdentityErrorDescriber>();
        services.AddScoped<OrganizationAdminService>();
        services.AddScoped<Notifier>();
        services.AddScoped<DeadlineReminderService>();
        services.AddScoped<Expertise.Infrastructure.Eds.EdsAccountService>();
        services.AddSingleton<Expertise.Infrastructure.Files.IFileStorage>(
            new Expertise.Infrastructure.Files.LocalFileStorage(Path.Combine(Path.GetTempPath(), "expertise-tests-chat")));
        services.AddSingleton<Expertise.Infrastructure.Files.IAntivirusScanner, Expertise.Infrastructure.Files.EicarStubScanner>();
        services.AddScoped<Expertise.Infrastructure.Chat.ChatService>();
        // ЭЦП документов: учебный УЦ общий для всех тестов процесса.
        var edsOptions = Microsoft.Extensions.Options.Options.Create(new Expertise.Infrastructure.Eds.EdsOptions
            { AllowTestCa = true, TrustedRootsPath = Path.Combine(SharedCa.Value.Dir, "roots") });
        services.AddSingleton(edsOptions);
        services.AddSingleton(new Expertise.Infrastructure.Eds.EdsTrustStore(edsOptions, SharedCa.Value.Ca, SharedCa.Value.Dir));
        services.AddHttpClient();
        services.AddScoped<Expertise.Infrastructure.Eds.EdsDocumentVerifier>();
        services.AddScoped<Expertise.Infrastructure.Contracts.ContractService>();
        return services.BuildServiceProvider();
    }

    public static readonly Lazy<(string Dir, Expertise.Infrastructure.Eds.EdsTestCa Ca)> SharedCa = new(() =>
    {
        var dir = Path.Combine(Path.GetTempPath(), "expertise-tests-ca-" + Environment.ProcessId);
        return (dir, new Expertise.Infrastructure.Eds.EdsTestCa(dir, TimeProvider.System));
    });

    /// <summary>Сервисы «от имени» пользователя: свой контейнер с его ICurrentUser над той же базой.</summary>
    public ServiceProvider As(string key)
    {
        var u = Users[key];
        var roles = Services.CreateScope().ServiceProvider.GetRequiredService<UserManager<AppUser>>()
            .GetRolesAsync(u).GetAwaiter().GetResult().ToArray();
        return Build(DbName, new FakeCurrentUser(u.OrganizationId, u.Id, roles));
    }

    public ServiceProvider System() => Build(DbName, new FakeCurrentUser(null));

    public async ValueTask DisposeAsync() => await Services.DisposeAsync();
}

internal static class AssertExtensions
{
    public static void ShouldBe(this bool value) => Assert.True(value);
}

public class NotifierTests
{
    [Fact]
    public async Task Role_notification_goes_to_active_users_of_that_organization_except_author()
    {
        await using var w = await IdentityWorld.CreateAsync();
        await using (var sp = w.As("lead"))
        {
            var db = sp.GetRequiredService<AppDbContext>();
            var notify = sp.GetRequiredService<Notifier>();
            await notify.ToRolesAsync(w.Alfa.Id, [Roles.GroupLead, Roles.Signer, Roles.Customer], "Тест");
            await db.SaveChangesAsync();
        }

        await using var sys = w.System();
        var recipients = await sys.GetRequiredService<AppDbContext>().Notifications.IgnoreQueryFilters()
            .Select(n => n.UserId).ToListAsync();

        Assert.Equal([w.Users["signer"].Id], recipients); // автор (lead) не получает, заказчик — из другой организации
    }

    [Fact]
    public async Task User_sees_only_own_notifications()
    {
        await using var w = await IdentityWorld.CreateAsync();
        await using (var sys = w.System())
        {
            var db = sys.GetRequiredService<AppDbContext>();
            db.Notifications.AddRange(
                new Notification { UserId = w.Users["expert"].Id, Title = "Эксперту", CreatedAt = DateTime.UtcNow },
                new Notification { UserId = w.Users["customer"].Id, Title = "Заказчику", CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        await using var asExpert = w.As("expert");
        var visible = await asExpert.GetRequiredService<AppDbContext>().Notifications.Select(n => n.Title).ToListAsync();
        Assert.Equal(["Эксперту"], visible);
    }

    [Fact]
    public async Task Deadline_reminders_are_sent_once_per_state()
    {
        await using var w = await IdentityWorld.CreateAsync();
        var today = DateOnly.FromDateTime(DateTime.Now);
        Guid sectionId;
        await using (var sys = w.System())
        {
            var db = sys.GetRequiredService<AppDbContext>();
            var project = new Project
            {
                RegistrationNumber = "КВЭ-2026-00009", Name = "Объект", ObjectAddress = "Астана",
                ExpertOrganizationId = w.Alfa.Id, CustomerOrganizationId = w.Customer.Id
            };
            var doc = DocumentFile.CreateFor(project, "ПЗ");
            doc.AddVersion("pz.pdf", "application/pdf", 1, new string('a', 64), "x", Guid.NewGuid(), DateTime.UtcNow);
            project.Documents.Add(doc);
            project.Submit(DateTime.UtcNow);
            var c = project.Accept(DateTime.UtcNow);
            c.GroupLeadUserId = w.Users["lead"].Id;
            foreach (var s in c.Sections)
                s.AssignExpert(w.Users["expert"].Id, w.Users["lead"].Id, "Аттестат", DateTime.UtcNow);
            c.ChangeStatus(CaseStatus.InReview);
            var ar = c.Sections.Single(s => s.Code == "АР");
            ar.DueDate = today.AddDays(1);
            sectionId = ar.Id;
            var remark = c.AddRemark(ar, w.Users["expert"].Id, "Замечание", RemarkCategory.Minor, DateTime.UtcNow);
            remark.ResponseDueDate = today.AddDays(-1);
            remark.Send();
            db.Projects.Add(project);
            await db.SaveChangesAsync();
        }

        async Task<int> Run()
        {
            await using var sys = w.System();
            return await sys.GetRequiredService<DeadlineReminderService>().RunAsync();
        }

        Assert.Equal(2, await Run());  // эксперту — «скоро срок», заказчику — «ответ просрочен»
        Assert.Equal(0, await Run());  // повторно не шлём

        // Срок раздела перенесли в прошлое — теперь это новое событие «просрочено».
        await using (var sys = w.System())
        {
            var db = sys.GetRequiredService<AppDbContext>();
            (await db.CaseSections.IgnoreQueryFilters().SingleAsync(s => s.Id == sectionId)).DueDate = today.AddDays(-1);
            await db.SaveChangesAsync();
        }
        Assert.Equal(1, await Run());

        await using var check = w.System();
        var titles = await check.GetRequiredService<AppDbContext>().Notifications.IgnoreQueryFilters()
            .OrderBy(n => n.CreatedAt).Select(n => new { n.UserId, n.Title }).ToListAsync();
        Assert.Contains(titles, t => t.UserId == w.Users["expert"].Id && t.Title.StartsWith("Просрочен срок раздела АР"));
        Assert.Contains(titles, t => t.UserId == w.Users["customer"].Id && t.Title.StartsWith("Просрочен срок ответа"));
    }
}

public class OrganizationAdminTests
{
    [Fact]
    public void Temporary_password_meets_policy()
    {
        for (var i = 0; i < 50; i++)
        {
            var p = OrganizationAdminService.GenerateTemporaryPassword();
            Assert.Equal(14, p.Length);
            Assert.Contains(p, char.IsUpper);
            Assert.Contains(p, char.IsLower);
            Assert.Contains(p, char.IsDigit);
            Assert.Contains(p, ch => !char.IsLetterOrDigit(ch));
        }
    }

    [Fact]
    public async Task Admin_creates_staff_with_temporary_password_and_allowed_roles_only()
    {
        await using var w = await IdentityWorld.CreateAsync();
        await using var sp = w.As("admin");
        var admin = sp.GetRequiredService<OrganizationAdminService>();
        var users = sp.GetRequiredService<UserManager<AppUser>>();

        var account = await admin.CreateUserAsync("Новый Эксперт", "new@test", [Roles.Expert, Roles.Signer]);
        var created = await users.FindByIdAsync(account.UserId.ToString());

        Assert.NotNull(created);
        Assert.True(created.MustChangePassword);
        Assert.Equal(w.Alfa.Id, created.OrganizationId);
        Assert.True(await users.CheckPasswordAsync(created, account.TemporaryPassword));

        var wrongRole = await Assert.ThrowsAsync<DomainException>(() =>
            admin.CreateUserAsync("Х", "x@test", [Roles.Customer]));
        Assert.Contains("недоступна", wrongRole.Message);

        var duplicate = await Assert.ThrowsAsync<DomainException>(() =>
            admin.CreateUserAsync("Дубль", "new@test", [Roles.Expert]));
        Assert.Contains("уже используется", duplicate.Message); // сообщение Identity — по-русски
    }

    [Fact]
    public async Task Admin_cannot_lock_themselves_out_or_touch_other_organization()
    {
        await using var w = await IdentityWorld.CreateAsync();
        await using var sp = w.As("admin");
        var admin = sp.GetRequiredService<OrganizationAdminService>();
        var me = w.Users["admin"].Id;

        await Assert.ThrowsAsync<DomainException>(() => admin.SetBlockedAsync(me, true));
        await Assert.ThrowsAsync<DomainException>(() => admin.SetRolesAsync(me, [Roles.Expert]));
        await Assert.ThrowsAsync<DomainException>(() => admin.ResetPasswordAsync(me));

        var foreign = await Assert.ThrowsAsync<DomainException>(() => admin.SetBlockedAsync(w.Users["betaExpert"].Id, true));
        Assert.Contains("не найден", foreign.Message);
        Assert.DoesNotContain(await admin.ListStaffAsync(), s => s.Id == w.Users["betaExpert"].Id);
    }

    [Fact]
    public async Task Blocked_user_cannot_sign_in_and_unblock_restores_access()
    {
        await using var w = await IdentityWorld.CreateAsync();
        await using var sp = w.As("admin");
        var admin = sp.GetRequiredService<OrganizationAdminService>();
        var users = sp.GetRequiredService<UserManager<AppUser>>();
        var expertId = w.Users["expert"].Id;

        await admin.SetBlockedAsync(expertId, true);
        var expert = (await users.FindByIdAsync(expertId.ToString()))!;
        Assert.True(await users.IsLockedOutAsync(expert));
        Assert.True((await admin.ListStaffAsync()).Single(s => s.Id == expertId).IsBlocked);

        await admin.SetBlockedAsync(expertId, false);
        expert = (await users.FindByIdAsync(expertId.ToString()))!;
        Assert.False(await users.IsLockedOutAsync(expert));
    }

    [Fact]
    public async Task Conflict_rules_only_for_own_experts_and_without_duplicates()
    {
        await using var w = await IdentityWorld.CreateAsync();
        await using var sp = w.As("admin");
        var admin = sp.GetRequiredService<OrganizationAdminService>();
        var db = sp.GetRequiredService<AppDbContext>();

        await admin.AddConflictRuleAsync(w.Users["expert"].Id, w.Customer.Id, "Родственник директора", true);
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<DomainException>(() =>
            admin.AddConflictRuleAsync(w.Users["expert"].Id, w.Customer.Id, "Ещё раз", false));
        await Assert.ThrowsAsync<DomainException>(() =>
            admin.AddConflictRuleAsync(w.Users["betaExpert"].Id, w.Customer.Id, "Чужой эксперт", true));

        var rules = await admin.ListConflictRulesAsync();
        Assert.Equal("Родственник директора", Assert.Single(rules).Reason);

        // Проверка при назначении видит новое правило.
        var check = await new Expertise.Infrastructure.Cases.ConflictOfInterestChecker(db)
            .CheckAsync(w.Users["expert"].Id, w.Customer.Id);
        Assert.True(check.IsBlocked);
    }

    [Fact]
    public async Task Chamber_registers_organization_with_first_admin()
    {
        await using var w = await IdentityWorld.CreateAsync();
        await using var sp = w.As("palata");
        var admin = sp.GetRequiredService<OrganizationAdminService>();
        var users = sp.GetRequiredService<UserManager<AppUser>>();

        await Assert.ThrowsAsync<DomainException>(() =>
            admin.CreateOrganizationAsync("Гамма", "12345", OrganizationType.ExpertOrganization, "Админ", "g@test"));
        await Assert.ThrowsAsync<DomainException>(() =>
            admin.CreateOrganizationAsync("Дубль", w.Alfa.Bin, OrganizationType.ExpertOrganization, "Админ", "g@test"));

        var (org, account) = await admin.CreateOrganizationAsync(
            "ТОО «Гамма Эксперт»", "123456789012", OrganizationType.ExpertOrganization, "Админ Гаммы", "g@test");

        var user = (await users.FindByIdAsync(account.UserId.ToString()))!;
        Assert.Equal(org.Id, user.OrganizationId);
        Assert.Equal([Roles.OrgAdmin], await users.GetRolesAsync(user));
        Assert.Contains(await admin.ListOrganizationsAsync(), o => o.Bin == "123456789012" && o.Users == 1);
    }

    [Fact]
    public async Task Failed_first_user_does_not_leave_empty_organization()
    {
        await using var w = await IdentityWorld.CreateAsync();
        await using var sp = w.As("palata");
        var admin = sp.GetRequiredService<OrganizationAdminService>();

        // E-mail уже занят — пользователь не создастся, и организация тоже не должна остаться.
        await Assert.ThrowsAsync<DomainException>(() =>
            admin.CreateOrganizationAsync("Дельта", "999999999999", OrganizationType.Customer, "Кто-то", "admin@test"));
        Assert.DoesNotContain(await admin.ListOrganizationsAsync(), o => o.Bin == "999999999999");
    }

    [Fact]
    public async Task Organization_registry_is_only_for_chamber()
    {
        await using var w = await IdentityWorld.CreateAsync();
        await using var sp = w.As("admin");
        await Assert.ThrowsAsync<DomainException>(() =>
            sp.GetRequiredService<OrganizationAdminService>().ListOrganizationsAsync());
    }
}
