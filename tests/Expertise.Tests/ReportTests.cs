using System.Text;
using Expertise.Domain.Cases;
using Expertise.Domain.Common;
using Expertise.Domain.Documents;
using Expertise.Domain.Organizations;
using Expertise.Domain.Projects;
using Expertise.Domain.Remarks;
using Expertise.Infrastructure.Identity;
using Expertise.Infrastructure.Reports;
using Microsoft.AspNetCore.Identity;

namespace Expertise.Tests;

public class CsvTests
{
    [Fact]
    public void Csv_is_excel_friendly_and_escaped()
    {
        var bytes = Csv.Build(["Имя", "Значение"],
        [
            ["Текст; с разделителем", 1.5],
            ["Кавычка \"внутри\"", -3],
            ["=HYPERLINK(\"http://evil\")", null]
        ]);

        Assert.Equal(Encoding.UTF8.GetPreamble(), bytes[..3]); // BOM — Excel поймёт кодировку
        var lines = Encoding.UTF8.GetString(bytes[3..]).TrimEnd().Split(Environment.NewLine);

        Assert.Equal("Имя;Значение", lines[0]);
        Assert.Equal("\"Текст; с разделителем\";1,5", lines[1]);         // десятичная запятая
        Assert.Equal("\"Кавычка \"\"внутри\"\"\";-3", lines[2]);         // отрицательное число не трогаем
        Assert.Equal("\"'=HYPERLINK(\"\"http://evil\"\")\";", lines[3]); // формула обезврежена
    }
}

public class ReportServiceTests
{
    private static readonly DateTime Now = DateTime.UtcNow;
    private static DateOnly Today => DateOnly.FromDateTime(DateTime.Now);

    private record World(string Db, Organization Chamber, Organization Alfa, Organization Beta, Guid Expert1, Guid Expert2);

    /// <summary>
    /// Две экспертные организации. У «Альфы» дело на рассмотрении: раздел АР просрочен,
    /// раздел КР истекает через 2 дня, заказчик просрочил ответ на замечание. У «Беты» — пустое дело.
    /// </summary>
    private static async Task<World> SeedAsync()
    {
        var dbName = Guid.NewGuid().ToString();
        var chamber = new Organization { Name = "Палата", Bin = "000000000001", Type = OrganizationType.Chamber };
        var alfa = new Organization { Name = "Альфа", Bin = "000000000002", Type = OrganizationType.ExpertOrganization };
        var beta = new Organization { Name = "Бета", Bin = "000000000003", Type = OrganizationType.ExpertOrganization };
        var customer = new Organization { Name = "Заказчик", Bin = "000000000004", Type = OrganizationType.Customer };

        var expertRole = new AppRole { Id = Guid.NewGuid(), Name = Roles.Expert, NormalizedName = Roles.Expert.ToUpperInvariant() };
        var expert1 = new AppUser { Id = Guid.NewGuid(), UserName = "e1", FullName = "Эксперт Один", OrganizationId = alfa.Id };
        var expert2 = new AppUser { Id = Guid.NewGuid(), UserName = "e2", FullName = "Эксперт Два", OrganizationId = alfa.Id };
        var expertBeta = new AppUser { Id = Guid.NewGuid(), UserName = "e3", FullName = "Эксперт Беты", OrganizationId = beta.Id };

        var c = NewCase(alfa, customer, "КВЭ-2026-00001");
        c.GroupLeadUserId = Guid.NewGuid();
        c.DueDate = Today.AddDays(20);
        foreach (var s in c.Sections)
            s.AssignExpert(s.Code == "АР" ? expert1.Id : expert2.Id, c.GroupLeadUserId.Value, "Аттестат", Now);
        c.ChangeStatus(CaseStatus.InReview);
        var ar = c.Sections.Single(s => s.Code == "АР");
        ar.DueDate = Today.AddDays(-3);
        c.Sections.Single(s => s.Code == "КР").DueDate = Today.AddDays(2);
        var remark = c.AddRemark(ar, expert1.Id, "Не обоснована ширина эвакуационного выхода", RemarkCategory.Critical, Now);
        remark.ResponseDueDate = Today.AddDays(-1);
        remark.Send();

        var betaCase = NewCase(beta, customer, "КВЭ-2026-00002");

        await using var db = TestDb.Create(dbName, organizationId: null);
        db.Organizations.AddRange(chamber, customer);
        db.Roles.Add(expertRole);
        db.Users.AddRange(expert1, expert2, expertBeta);
        db.UserRoles.AddRange(
            new IdentityUserRole<Guid> { UserId = expert1.Id, RoleId = expertRole.Id },
            new IdentityUserRole<Guid> { UserId = expert2.Id, RoleId = expertRole.Id },
            new IdentityUserRole<Guid> { UserId = expertBeta.Id, RoleId = expertRole.Id });
        db.Projects.AddRange(c.Project!, betaCase.Project!);
        await db.SaveChangesAsync();
        return new World(dbName, chamber, alfa, beta, expert1.Id, expert2.Id);
    }

    private static ExpertCase NewCase(Organization expert, Organization customer, string number)
    {
        var project = new Project
        {
            RegistrationNumber = number, Name = "Секретный объект", ObjectAddress = "Астана",
            ExpertOrganizationId = expert.Id, ExpertOrganization = expert,
            CustomerOrganizationId = customer.Id, CustomerOrganization = customer
        };
        var doc = DocumentFile.CreateFor(project, "ПЗ");
        doc.AddVersion("pz.pdf", "application/pdf", 1, new string('a', 64), "x", Guid.NewGuid(), Now);
        project.Documents.Add(doc);
        project.Submit(Now);
        return project.Accept(Now);
    }

    private static ReportService Service(string db, Guid orgId, params string[] roles) =>
        new(TestDb.Create(db, new FakeCurrentUser(orgId, null, roles)),
            new FakeCurrentUser(orgId, null, roles), TimeProvider.System);

    [Fact]
    public async Task Deadlines_show_overdue_section_and_customer_response_and_upcoming_section()
    {
        var w = await SeedAsync();
        var r = await Service(w.Db, w.Alfa.Id).BuildAsync(ReportPeriod.All);

        Assert.Contains(r.Overdue, i => i is { Kind: "Раздел", DaysLate: 3 } && i.What.StartsWith("АР"));
        Assert.Contains(r.Overdue, i => i is { Kind: "Ответ на замечание", DaysLate: 1 } && i.Responsible.Contains("Заказчик"));
        Assert.Contains(r.DueSoon, i => i is { Kind: "Раздел", DaysLate: -2 } && i.What.StartsWith("КР"));
        Assert.DoesNotContain(r.DueSoon, i => i.Kind == "Дело"); // срок дела через 20 дней — не «скоро»
    }

    [Fact]
    public async Task Workload_counts_sections_and_remarks_per_expert()
    {
        var w = await SeedAsync();
        var r = await Service(w.Db, w.Alfa.Id).BuildAsync(ReportPeriod.All);

        var one = r.Workload.Single(x => x.UserId == w.Expert1);
        Assert.Equal((1, 1, 1, 1), (one.ActiveSections, one.OverdueSections, one.RemarksIssued, one.CriticalRemarks));

        var two = r.Workload.Single(x => x.UserId == w.Expert2);
        Assert.Equal(7, two.ActiveSections); // остальные 7 разделов
        Assert.DoesNotContain(r.Workload, x => x.Name == "Эксперт Беты");
    }

    [Fact]
    public async Task Organization_report_does_not_include_other_organization()
    {
        var w = await SeedAsync();
        var r = await Service(w.Db, w.Beta.Id).BuildAsync(ReportPeriod.All);

        Assert.Equal(1, r.Statuses.CasesTotal);
        Assert.Empty(r.Overdue);
        Assert.DoesNotContain(r.Workload, x => x.UserId == w.Expert1);
    }

    [Fact]
    public async Task Chamber_analytics_is_only_for_chamber_admin()
    {
        var w = await SeedAsync();

        await Assert.ThrowsAsync<DomainException>(() =>
            Service(w.Db, w.Alfa.Id, Roles.SystemAdmin).BuildChamberAsync(ReportPeriod.All));
        await Assert.ThrowsAsync<DomainException>(() =>
            Service(w.Db, w.Chamber.Id, Roles.Auditor).BuildChamberAsync(ReportPeriod.All));
    }

    [Fact]
    public async Task Chamber_sees_all_organizations_in_aggregate()
    {
        var w = await SeedAsync();
        var r = await Service(w.Db, w.Chamber.Id, Roles.SystemAdmin).BuildChamberAsync(ReportPeriod.All);

        Assert.Equal(2, r.CasesTotal);
        Assert.Equal(["Альфа", "Бета"], r.ByOrganization.Select(o => o.Organization));
        var alfa = r.ByOrganization[0];
        Assert.Equal((1, 2, 1.0), (alfa.Cases, alfa.Experts, alfa.RemarksPerCase));
        Assert.Equal(4.0, alfa.ActiveSectionsPerExpert); // 8 разделов на 2 экспертов

        // В отчёте нет ни одной строки с данными объекта — только числа и названия организаций-членов.
        var text = string.Join("|", r.ByOrganization.Select(o => o.ToString()));
        Assert.DoesNotContain("Секретный объект", text);
        Assert.DoesNotContain("КВЭ-2026", text);
    }

    [Fact]
    public async Task Period_filter_excludes_cases_accepted_outside_it()
    {
        var w = await SeedAsync();
        var past = new ReportPeriod(Today.AddYears(-2), Today.AddYears(-1));

        var r = await Service(w.Db, w.Alfa.Id).BuildAsync(past);
        var chamber = await Service(w.Db, w.Chamber.Id, Roles.SystemAdmin).BuildChamberAsync(past);

        Assert.Equal(0, r.Statuses.CasesTotal);
        Assert.Equal(0, chamber.CasesTotal);
        Assert.NotEmpty(r.Overdue); // сроки — текущее состояние, период на них не влияет
    }
}
