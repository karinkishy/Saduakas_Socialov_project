using Expertise.Domain.Documents;
using Expertise.Domain.Organizations;
using Expertise.Domain.Projects;
using Microsoft.EntityFrameworkCore;

namespace Expertise.Tests;

/// <summary>Критерий приёмки п. 11 ТЗ: изоляция данных между двумя и более организациями.</summary>
public class TenantIsolationTests
{
    private readonly string _db = Guid.NewGuid().ToString();
    private readonly Guid _alfa = Guid.NewGuid();
    private readonly Guid _beta = Guid.NewGuid();
    private readonly Guid _customer = Guid.NewGuid();
    private readonly Guid _alfaProjectId;
    private readonly Guid _alfaFileVersionId;

    public TenantIsolationTests()
    {
        using var db = TestDb.Create(_db, organizationId: null);
        db.Organizations.AddRange(
            new Organization { Id = _alfa, Name = "Альфа", Bin = "1", Type = OrganizationType.ExpertOrganization },
            new Organization { Id = _beta, Name = "Бета", Bin = "2", Type = OrganizationType.ExpertOrganization },
            new Organization { Id = _customer, Name = "Заказчик", Bin = "3", Type = OrganizationType.Customer });

        var a1 = NewProject("A-1", _alfa);
        var a2 = NewProject("A-2", _alfa);
        var b1 = NewProject("B-1", _beta);

        var doc = DocumentFile.CreateFor(a1, "АР");
        var version = doc.AddVersion("ar.pdf", "application/pdf", 10, new string('a', 64), "x", Guid.NewGuid(), DateTime.UtcNow);
        a1.Documents.Add(doc);

        db.Projects.AddRange(a1, a2, b1);
        db.SaveChanges();

        _alfaProjectId = a1.Id;
        _alfaFileVersionId = version.Id;
    }

    private Project NewProject(string number, Guid expertOrg) => new()
    {
        RegistrationNumber = number,
        Name = number,
        ObjectAddress = "Астана",
        ExpertOrganizationId = expertOrg,
        CustomerOrganizationId = _customer
    };

    [Fact]
    public async Task Expert_organization_sees_only_its_own_projects()
    {
        await using var alfa = TestDb.Create(_db, _alfa);
        await using var beta = TestDb.Create(_db, _beta);

        Assert.Equal(["A-1", "A-2"], await alfa.Projects.Select(p => p.RegistrationNumber).OrderBy(n => n).ToListAsync());
        Assert.Equal(["B-1"], await beta.Projects.Select(p => p.RegistrationNumber).ToListAsync());
    }

    [Fact]
    public async Task Customer_sees_its_projects_in_all_expert_organizations()
    {
        await using var customer = TestDb.Create(_db, _customer);
        Assert.Equal(3, await customer.Projects.CountAsync());
    }

    [Fact]
    public async Task Other_organization_cannot_open_project_even_knowing_its_id()
    {
        await using var beta = TestDb.Create(_db, _beta);
        Assert.Null(await beta.Projects.FirstOrDefaultAsync(p => p.Id == _alfaProjectId));
    }

    [Fact]
    public async Task Other_organization_cannot_download_file_version()
    {
        await using var alfa = TestDb.Create(_db, _alfa);
        await using var beta = TestDb.Create(_db, _beta);

        Assert.NotNull(await alfa.FileVersions.FirstOrDefaultAsync(v => v.Id == _alfaFileVersionId));
        Assert.Null(await beta.FileVersions.FirstOrDefaultAsync(v => v.Id == _alfaFileVersionId));
    }

    [Fact]
    public async Task Anonymous_user_sees_nothing()
    {
        await using var anonymous = TestDb.Create(_db, organizationId: null);
        Assert.Equal(0, await anonymous.Projects.CountAsync());
    }
}
