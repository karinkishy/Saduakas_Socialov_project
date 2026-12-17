using System.Text;
using Expertise.Domain.Cases;
using Expertise.Domain.Common;
using Expertise.Domain.Documents;
using Expertise.Domain.Organizations;
using Expertise.Domain.Projects;
using Expertise.Infrastructure.Files;
using Expertise.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Expertise.Infrastructure.Persistence;

/// <summary>
/// Демонстрационные данные: Палата, две экспертные организации, заказчик,
/// пользователи всех ролей и три проекта. Нужны, чтобы на защите показать изоляцию данных.
/// Все названия и адреса вымышленные.
/// </summary>
public static class DbSeeder
{
    /// <summary>Общий пароль всех демо-пользователей (только для учебного стенда!).</summary>
    public const string DemoPassword = "Demo123!";

    public record DemoAccount(string Email, string FullName, string OrgKey, string Role);

    public static readonly DemoAccount[] DemoAccounts =
    [
        new("admin@palata.test", "Оператор Системы", "palata", Roles.SystemAdmin),
        new("orgadmin@alfa.test", "Админ Альфа", "alfa", Roles.OrgAdmin),
        new("lead@alfa.test", "Руководитель Альфа", "alfa", Roles.GroupLead),
        new("expert1@alfa.test", "Эксперт Альфа-1", "alfa", Roles.Expert),
        new("expert2@alfa.test", "Эксперт Альфа-2", "alfa", Roles.Expert),
        new("signer@alfa.test", "Подписант Альфа", "alfa", Roles.Signer),
        new("auditor@alfa.test", "Аудитор Альфа", "alfa", Roles.Auditor),
        new("lead@beta.test", "Руководитель Бета", "beta", Roles.GroupLead),
        new("expert@beta.test", "Эксперт Бета", "beta", Roles.Expert),
        new("customer@zakazchik.test", "Заказчик Демо", "customer", Roles.Customer),
        new("support@palata.test", "Техподдержка Оператора", "palata", Roles.Support)
    ];

    /// <summary>
    /// Демо-учётные записи, добавленные позже первого запуска (например, техподдержка),
    /// создаются и в уже заполненной базе.
    /// </summary>
    private static async Task EnsureLateAccountsAsync(AppDbContext db, UserManager<AppUser> userManager, CancellationToken ct)
    {
        var orgByKey = new Dictionary<string, string> { ["palata"] = "000000000001" };
        foreach (var acc in DemoAccounts.Where(a => a.Role == Roles.Support))
        {
            if (await userManager.FindByEmailAsync(acc.Email) is not null)
                continue;
            var org = await db.Organizations.FirstOrDefaultAsync(o => o.Bin == orgByKey[acc.OrgKey], ct);
            if (org is null)
                continue;
            var user = new AppUser
            {
                UserName = acc.Email, Email = acc.Email, EmailConfirmed = true,
                FullName = acc.FullName, OrganizationId = org.Id
            };
            if ((await userManager.CreateAsync(user, DemoPassword)).Succeeded)
                await userManager.AddToRoleAsync(user, acc.Role);
        }
    }

    public static async Task SeedAsync(AppDbContext db, UserManager<AppUser> userManager,
        RoleManager<AppRole> roleManager, IFileStorage storage, CancellationToken ct = default)
    {
        foreach (var role in Roles.All)
            if (!await roleManager.RoleExistsAsync(role))
                await roleManager.CreateAsync(new AppRole(role));

        if (await db.Organizations.AnyAsync(ct))
        {
            await EnsureLateAccountsAsync(db, userManager, ct);
            return; // уже заполнено
        }

        var now = DateTime.UtcNow;
        var orgs = new Dictionary<string, Organization>
        {
            ["palata"] = new() { Name = "Палата экспертных организаций (демо)", Bin = "000000000001", Type = OrganizationType.Chamber },
            ["alfa"] = new() { Name = "ТОО «Альфа Эксперт»", Bin = "000000000002", Type = OrganizationType.ExpertOrganization },
            ["beta"] = new() { Name = "ТОО «Бета Эксперт»", Bin = "000000000003", Type = OrganizationType.ExpertOrganization },
            ["customer"] = new() { Name = "ТОО «Демо Заказчик»", Bin = "000000000004", Type = OrganizationType.Customer }
        };
        db.Organizations.AddRange(orgs.Values);
        await db.SaveChangesAsync(ct);

        var users = new Dictionary<string, AppUser>();
        foreach (var acc in DemoAccounts)
        {
            var user = new AppUser
            {
                UserName = acc.Email,
                Email = acc.Email,
                EmailConfirmed = true,
                FullName = acc.FullName,
                OrganizationId = orgs[acc.OrgKey].Id
            };
            var result = await userManager.CreateAsync(user, DemoPassword);
            if (!result.Succeeded)
                throw new InvalidOperationException(string.Join("; ", result.Errors.Select(e => e.Description)));
            await userManager.AddToRoleAsync(user, acc.Role);
            users[acc.Email] = user;
        }

        var customer = users["customer@zakazchik.test"];

        // Проект 1 — Альфа, принят в экспертизу 20 дней назад, часть разделов назначена.
        // У разделов есть сроки: КР уже просрочен, АР истекает через 3 дня — это видно в отчётах (п. 5.6).
        var accepted = now.AddDays(-20);
        var p1 = NewProject("КВЭ-2026-00001", "Жилой комплекс «Демо-Парк», 1 очередь",
            "г. Астана, район Есиль, ул. Учебная, 1", orgs["alfa"], orgs["customer"], customer.Id, accepted.AddDays(-2));
        await AttachDemoFileAsync(p1, "Раздел АР. Архитектурные решения", "AR.pdf", storage, customer.Id, accepted.AddDays(-2), ct);
        await AttachDemoFileAsync(p1, "Раздел КР. Конструктивные решения", "KR.pdf", storage, customer.Id, accepted.AddDays(-2), ct);
        p1.Submit(accepted.AddDays(-1));
        var case1 = p1.Accept(accepted);
        case1.GroupLeadUserId = users["lead@alfa.test"].Id;
        case1.DueDate = DateOnly.FromDateTime(accepted.AddDays(30));
        var lead = users["lead@alfa.test"].Id;
        var ar = case1.Sections.Single(s => s.Code == "АР");
        ar.AssignExpert(users["expert1@alfa.test"].Id, lead, "Профильная аттестация «Архитектура»", accepted);
        ar.DueDate = DateOnly.FromDateTime(now.AddDays(3));
        var kr = case1.Sections.Single(s => s.Code == "КР");
        kr.AssignExpert(users["expert2@alfa.test"].Id, lead, "Профильная аттестация «Конструкции»", accepted);
        kr.DueDate = DateOnly.FromDateTime(now.AddDays(-2));

        // Проект 2 — Альфа, черновик заказчика.
        var p2 = NewProject("КВЭ-2026-00002", "Школа на 600 ученических мест",
            "г. Астана, район Алматы, ул. Учебная, 15", orgs["alfa"], orgs["customer"], customer.Id, now);

        // Проект 3 — Бета, подан и ждёт проверки комплектности.
        var p3 = NewProject("КВЭ-2026-00003", "Административное здание",
            "г. Астана, район Сарыарка, пр. Демонстрационный, 7", orgs["beta"], orgs["customer"], customer.Id, now);
        await AttachDemoFileAsync(p3, "Пояснительная записка", "PZ.pdf", storage, customer.Id, now, ct);
        p3.Submit(now);

        db.Projects.AddRange(p1, p2, p3);

        // Пример конфликта интересов: эксперт Бета ранее работал у заказчика.
        db.ConflictOfInterestRules.Add(new ConflictOfInterestRule
        {
            ExpertUserId = users["expert@beta.test"].Id,
            CustomerOrganizationId = orgs["customer"].Id,
            Reason = "Работал в организации заказчика менее 3 лет назад",
            IsBlocking = true
        });
        // И пример мягкого правила — назначить можно, но система предупредит.
        db.ConflictOfInterestRules.Add(new ConflictOfInterestRule
        {
            ExpertUserId = users["expert2@alfa.test"].Id,
            CustomerOrganizationId = orgs["customer"].Id,
            Reason = "Участвовал в экспертизе другого объекта этого заказчика в текущем году",
            IsBlocking = false
        });

        await db.SaveChangesAsync(ct);
    }

    private static Project NewProject(string number, string name, string address,
        Organization expertOrg, Organization customerOrg, Guid createdBy, DateTime now) => new()
    {
        RegistrationNumber = number,
        Name = name,
        ObjectAddress = address,
        DesignerName = "ТОО «Демо Проект»",
        Stage = ProjectStage.WorkingDesign,
        ExpertiseType = ExpertiseType.Comprehensive,
        ExpertOrganizationId = expertOrg.Id,
        CustomerOrganizationId = customerOrg.Id,
        CreatedByUserId = createdBy,
        CreatedAt = now
    };

    private static async Task AttachDemoFileAsync(Project project, string title, string fileName,
        IFileStorage storage, Guid uploadedBy, DateTime now, CancellationToken ct)
    {
        // Минимальный «PDF» — достаточно, чтобы пройти проверку сигнатуры и скачать файл.
        var bytes = Encoding.ASCII.GetBytes($"%PDF-1.4\n% Demo document: {fileName}\n%%EOF\n");
        using var stream = new MemoryStream(bytes);
        var stored = await storage.SaveAsync(stream, ct);

        var doc = DocumentFile.CreateFor(project, title);
        doc.AddVersion(fileName, "application/pdf", stored.SizeBytes, stored.Sha256, stored.StoragePath, uploadedBy, now);
        project.Documents.Add(doc);
    }
}
