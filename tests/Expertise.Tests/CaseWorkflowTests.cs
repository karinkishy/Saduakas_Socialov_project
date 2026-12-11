using Expertise.Domain.Cases;
using Expertise.Domain.Common;
using Expertise.Domain.Projects;
using Expertise.Domain.Remarks;
using Expertise.Infrastructure.Cases;

namespace Expertise.Tests;

public class CaseWorkflowTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>Дело на рассмотрении, все разделы назначены.</summary>
    private static ExpertCase CaseInReview()
    {
        var project = new Project
        {
            RegistrationNumber = "КВЭ-2026-00001",
            Name = "Тест",
            ObjectAddress = "Астана",
            ExpertOrganizationId = Guid.NewGuid(),
            CustomerOrganizationId = Guid.NewGuid()
        };
        var doc = Expertise.Domain.Documents.DocumentFile.CreateFor(project, "АР");
        doc.AddVersion("ar.pdf", "application/pdf", 1, new string('a', 64), "x", Guid.NewGuid(), Now);
        project.Documents.Add(doc);
        project.Submit(Now);

        var expertCase = project.Accept(Now);
        expertCase.GroupLeadUserId = Guid.NewGuid();
        foreach (var s in expertCase.Sections)
            s.AssignExpert(Guid.NewGuid(), expertCase.GroupLeadUserId.Value, "Аттестат", Now);
        expertCase.ChangeStatus(CaseStatus.InReview);
        return expertCase;
    }

    [Fact]
    public void Remarks_cannot_be_added_before_review_starts()
    {
        var p = new Project { RegistrationNumber = "1", Name = "x", ObjectAddress = "x" };
        var doc = Expertise.Domain.Documents.DocumentFile.CreateFor(p, "АР");
        doc.AddVersion("a.pdf", "application/pdf", 1, new string('a', 64), "x", Guid.NewGuid(), Now);
        p.Documents.Add(doc);
        p.Submit(Now);
        var expertCase = p.Accept(Now); // статус «Формирование группы»

        Assert.Throws<DomainException>(() =>
            expertCase.AddRemark(expertCase.Sections[0], Guid.NewGuid(), "текст", RemarkCategory.Minor, Now));
    }

    [Fact]
    public void Section_with_open_remark_cannot_be_closed()
    {
        var c = CaseInReview();
        var section = c.Sections[0];
        var remark = c.AddRemark(section, section.ExpertUserId!.Value, "Нет расчёта", RemarkCategory.Critical, Now);

        var ex = Assert.Throws<DomainException>(() => c.CloseSection(section));
        Assert.Contains("незакрытые замечания: 1", ex.Message);

        remark.Send();
        remark.AddResponse(Guid.NewGuid(), "Добавили расчёт", null, Now);
        remark.AcceptResponse(section.ExpertUserId!.Value, null, Now);
        remark.Close();

        c.CloseSection(section);
        Assert.Equal(SectionStatus.Closed, section.Status);
    }

    [Fact]
    public void Conclusion_preparation_requires_all_sections_closed()
    {
        var c = CaseInReview();
        Assert.Throws<DomainException>(() => c.ChangeStatus(CaseStatus.ConclusionPreparation));

        foreach (var s in c.Sections)
            c.CloseSection(s);
        c.ChangeStatus(CaseStatus.ConclusionPreparation);

        Assert.Equal(CaseStatus.ConclusionPreparation, c.Status);
    }

    [Fact]
    public void Draft_remark_is_hidden_from_customer_until_sent()
    {
        var c = CaseInReview();
        var remark = c.AddRemark(c.Sections[0], Guid.NewGuid(), "Текст", RemarkCategory.Minor, Now);
        Assert.False(remark.IsVisibleToCustomer);

        remark.Send();
        Assert.True(remark.IsVisibleToCustomer);
    }

    [Fact]
    public void Rejecting_response_requires_comment()
    {
        var c = CaseInReview();
        var remark = c.AddRemark(c.Sections[0], Guid.NewGuid(), "Текст", RemarkCategory.Minor, Now);
        remark.Send();
        remark.AddResponse(Guid.NewGuid(), "Ответ", null, Now);

        Assert.Throws<DomainException>(() => remark.RejectResponse(Guid.NewGuid(), "  ", Now));
    }
}

public class ConflictOfInterestTests
{
    [Fact]
    public async Task Blocking_and_warning_rules_are_reported_per_expert()
    {
        var dbName = Guid.NewGuid().ToString();
        var customer = Guid.NewGuid();
        var blocked = Guid.NewGuid();
        var warned = Guid.NewGuid();
        var clean = Guid.NewGuid();

        await using (var db = TestDb.Create(dbName, organizationId: null))
        {
            db.ConflictOfInterestRules.AddRange(
                new ConflictOfInterestRule { ExpertUserId = blocked, CustomerOrganizationId = customer, Reason = "Родство", IsBlocking = true },
                new ConflictOfInterestRule { ExpertUserId = warned, CustomerOrganizationId = customer, Reason = "Прошлый проект", IsBlocking = false },
                // Правило про другого заказчика не должно влиять.
                new ConflictOfInterestRule { ExpertUserId = clean, CustomerOrganizationId = Guid.NewGuid(), Reason = "Другое", IsBlocking = true });
            await db.SaveChangesAsync();
        }

        await using var context = TestDb.Create(dbName, organizationId: null);
        var result = await new ConflictOfInterestChecker(context).CheckManyAsync([blocked, warned, clean], customer);

        Assert.True(result[blocked].IsBlocked);
        Assert.True(result[warned].HasWarnings);
        Assert.False(result[warned].IsBlocked);
        Assert.Same(ConflictCheckResult.None, result[clean]);
    }
}
