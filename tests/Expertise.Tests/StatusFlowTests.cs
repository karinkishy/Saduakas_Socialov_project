using Expertise.Domain.Cases;
using Expertise.Domain.Common;
using Expertise.Domain.Documents;
using Expertise.Domain.Projects;
using Expertise.Domain.Remarks;

namespace Expertise.Tests;

public class StatusFlowTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);

    private static Project NewProject(bool withDocument = true)
    {
        var p = new Project
        {
            RegistrationNumber = "КВЭ-2026-00001",
            Name = "Тест",
            ObjectAddress = "Астана",
            ExpertOrganizationId = Guid.NewGuid(),
            CustomerOrganizationId = Guid.NewGuid()
        };
        if (withDocument)
        {
            var doc = DocumentFile.CreateFor(p, "АР");
            doc.AddVersion("ar.pdf", "application/pdf", 1, new string('a', 64), "x", Guid.NewGuid(), Now);
            p.Documents.Add(doc);
        }
        return p;
    }

    [Fact]
    public void Project_without_documents_cannot_be_submitted()
    {
        var ex = Assert.Throws<DomainException>(() => NewProject(withDocument: false).Submit(Now));
        Assert.Contains("без документов", ex.Message);
    }

    [Fact]
    public void Draft_project_cannot_be_accepted_directly()
    {
        Assert.Throws<DomainException>(() => NewProject().Accept(Now));
    }

    [Fact]
    public void Accepting_project_creates_case_with_default_sections()
    {
        var p = NewProject();
        p.Submit(Now);
        var expertCase = p.Accept(Now);

        Assert.Equal(ProjectStatus.Accepted, p.Status);
        Assert.Equal(CaseStatus.TeamForming, expertCase.Status);
        Assert.Equal(ExpertCase.DefaultSections.Length, expertCase.Sections.Count);
        Assert.Equal(p.ExpertOrganizationId, expertCase.ExpertOrganizationId);
    }

    [Fact]
    public void Returned_project_can_be_resubmitted()
    {
        var p = NewProject();
        p.Submit(Now);
        p.ReturnForCompletion("Нет раздела ПОС");
        Assert.Equal("Нет раздела ПОС", p.ReturnReason);

        p.Submit(Now);
        Assert.Equal(ProjectStatus.Submitted, p.Status);
        Assert.Null(p.ReturnReason);
    }

    [Fact]
    public void Case_cannot_start_review_until_all_sections_have_experts()
    {
        var p = NewProject();
        p.Submit(Now);
        var expertCase = p.Accept(Now);
        expertCase.GroupLeadUserId = Guid.NewGuid();

        Assert.Throws<DomainException>(() => expertCase.ChangeStatus(CaseStatus.InReview));

        foreach (var s in expertCase.Sections)
            s.AssignExpert(Guid.NewGuid(), expertCase.GroupLeadUserId.Value, "Аттестат", Now);
        expertCase.ChangeStatus(CaseStatus.InReview);

        Assert.Equal(CaseStatus.InReview, expertCase.Status);
    }

    [Fact]
    public void Reassigning_expert_keeps_history()
    {
        var section = new CaseSection { Code = "АР", Name = "Архитектура" };
        section.AssignExpert(Guid.NewGuid(), Guid.NewGuid(), "Первичное назначение", Now);
        section.AssignExpert(Guid.NewGuid(), Guid.NewGuid(), "Замена: отпуск", Now.AddDays(3));

        Assert.Equal(2, section.Assignments.Count);
        Assert.Single(section.Assignments, a => a.RevokedAt is null);
    }

    [Fact]
    public void Remark_full_cycle_with_rejected_response()
    {
        var p = NewProject();
        p.Submit(Now);
        var expertCase = p.Accept(Now);
        var remark = new Remark(expertCase, expertCase.Sections[0], Guid.NewGuid(), "Нет расчёта", RemarkCategory.Significant, Now);

        // Ответить на ещё не направленное замечание нельзя.
        Assert.Throws<DomainException>(() => remark.AddResponse(Guid.NewGuid(), "Ответ", null, Now));

        remark.Send();
        remark.AddResponse(Guid.NewGuid(), "Расчёт добавлен", null, Now);
        remark.RejectResponse(Guid.NewGuid(), "Расчёт неполный", Now);
        remark.AddResponse(Guid.NewGuid(), "Дополнили", null, Now);
        remark.AcceptResponse(Guid.NewGuid(), null, Now);
        remark.Close();

        Assert.Equal(RemarkStatus.Closed, remark.Status);
        Assert.Equal(4, remark.Messages.Count); // вся переписка сохранена
    }
}
