using Expertise.Domain.Cases;
using Expertise.Domain.Common;
using Expertise.Domain.Conclusions;
using Expertise.Domain.Documents;
using Expertise.Domain.Organizations;
using Expertise.Domain.Projects;
using Expertise.Infrastructure.Conclusions;
using Expertise.Infrastructure.Signing;
using Microsoft.AspNetCore.DataProtection;

namespace Expertise.Tests;

public class ConclusionTests
{
    internal static readonly DateTime Now = new(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);
    private static readonly string LongText = new('Т', 150);

    /// <summary>Дело на этапе подготовки заключения: все разделы назначены и закрыты.</summary>
    internal static ExpertCase CaseReadyForConclusion()
    {
        var customer = new Organization { Name = "Заказчик", Bin = "000000000004" };
        var expert = new Organization { Name = "Альфа", Bin = "000000000002" };
        var project = new Project
        {
            RegistrationNumber = "КВЭ-2026-00001",
            Name = "Школа",
            ObjectAddress = "Астана",
            ExpertOrganizationId = expert.Id,
            CustomerOrganizationId = customer.Id,
            CustomerOrganization = customer,
            ExpertOrganization = expert
        };
        var doc = DocumentFile.CreateFor(project, "АР");
        doc.AddVersion("ar.pdf", "application/pdf", 1, new string('a', 64), "x", Guid.NewGuid(), Now);
        project.Documents.Add(doc);
        project.Submit(Now);

        var c = project.Accept(Now);
        c.GroupLeadUserId = Guid.NewGuid();
        foreach (var s in c.Sections)
            s.AssignExpert(Guid.NewGuid(), c.GroupLeadUserId.Value, "Аттестат", Now);
        c.ChangeStatus(CaseStatus.InReview);
        foreach (var s in c.Sections)
            c.CloseSection(s);
        c.ChangeStatus(CaseStatus.ConclusionPreparation);
        return c;
    }

    internal static Signature Sig(Conclusion k, string role, Guid? userId = null, string? sha = null) => new()
    {
        SignerUserId = userId ?? Guid.NewGuid(),
        SignerName = "Тест",
        SignerRole = role,
        SignedSha256 = sha ?? k.ContentSha256!,
        SignatureBase64 = "x",
        PublicKeyPem = "x",
        KeyThumbprint = "x",
        SignedAt = Now
    };

    internal static Conclusion Frozen(ExpertCase c)
    {
        var k = c.CreateConclusion(ConclusionResult.Positive, LongText, Now);
        var snapshot = ConclusionDocument.BuildSnapshot(c, k, new Dictionary<Guid, string>(), Now);
        k.FreezeForSigning(snapshot, SignatureService.Sha256Hex(snapshot));
        return k;
    }

    [Fact]
    public void Conclusion_cannot_be_created_before_all_sections_closed()
    {
        var c = CaseReadyForConclusion();
        c.ChangeStatus(CaseStatus.InReview); // вернули на рассмотрение
        Assert.Throws<DomainException>(() => c.CreateConclusion(ConclusionResult.Positive, LongText, Now));
    }

    [Fact]
    public void Requisites_check_reports_short_text_and_negative_without_critical_remarks()
    {
        var c = CaseReadyForConclusion();
        var k = c.CreateConclusion(ConclusionResult.Negative, "коротко", Now);

        var errors = ConclusionDocument.ValidateRequisites(c, k);

        Assert.Contains(errors, e => e.Contains("слишком короткий"));
        Assert.Contains(errors, e => e.Contains("критическое замечание"));
    }

    [Fact]
    public void Frozen_conclusion_cannot_be_edited()
    {
        var k = Frozen(CaseReadyForConclusion());
        Assert.Equal(ConclusionStatus.OnSigning, k.Status);
        Assert.Throws<DomainException>(() => k.Edit(ConclusionResult.Negative, LongText));
    }

    [Fact]
    public void Signature_over_other_content_is_rejected()
    {
        var k = Frozen(CaseReadyForConclusion());
        Assert.Throws<DomainException>(() => k.AddSignature(Sig(k, Roles.GroupLead, sha: new string('0', 64)), Now));
    }

    [Fact]
    public void Same_role_cannot_sign_twice_and_unauthorized_role_cannot_sign()
    {
        var k = Frozen(CaseReadyForConclusion());
        k.AddSignature(Sig(k, Roles.GroupLead), Now);

        Assert.Throws<DomainException>(() => k.AddSignature(Sig(k, Roles.GroupLead), Now));
        Assert.Throws<DomainException>(() => k.AddSignature(Sig(k, Roles.Expert), Now));
    }

    [Fact]
    public void Both_required_signatures_complete_signing_and_case()
    {
        var c = CaseReadyForConclusion();
        var k = Frozen(c);

        Assert.False(k.AddSignature(Sig(k, Roles.GroupLead), Now));
        Assert.Throws<DomainException>(() => c.CompleteSigning()); // ещё не все подписи

        Assert.True(k.AddSignature(Sig(k, Roles.Signer), Now));
        c.CompleteSigning();

        Assert.Equal(ConclusionStatus.Signed, k.Status);
        Assert.Equal(CaseStatus.Signed, c.Status);
    }

    [Fact]
    public void Returning_to_draft_cancels_signatures()
    {
        var k = Frozen(CaseReadyForConclusion());
        k.AddSignature(Sig(k, Roles.GroupLead), Now);

        k.ReturnToDraft();

        Assert.Equal(ConclusionStatus.Draft, k.Status);
        Assert.Empty(k.Signatures);
        Assert.Null(k.ContentSha256);
    }

    [Fact]
    public void Correction_keeps_signed_version_and_creates_new_draft()
    {
        var c = CaseReadyForConclusion();
        var k = Frozen(c);
        k.AddSignature(Sig(k, Roles.GroupLead), Now);
        k.AddSignature(Sig(k, Roles.Signer), Now);
        c.CompleteSigning();

        var v2 = c.StartCorrection(Now);

        Assert.Equal(ConclusionStatus.Superseded, k.Status);
        Assert.Equal(2, v2.VersionNumber);
        Assert.Equal(ConclusionStatus.Draft, v2.Status);
        Assert.Same(v2, c.CurrentConclusion);
        Assert.Equal(CaseStatus.ConclusionPreparation, c.Status);
    }
}

public class SignatureServiceTests
{
    [Fact]
    public async Task Signature_verifies_and_detects_tampering()
    {
        var dbName = Guid.NewGuid().ToString();
        await using var db = TestDb.Create(dbName, organizationId: null);
        var service = new SignatureService(db, new EphemeralDataProtectionProvider(), TimeProvider.System);
        var userId = Guid.NewGuid();

        const string content = "{\"Text\":\"Заключение положительное\"}";
        var signed = await service.SignAsync(userId, content);
        await db.SaveChangesAsync();

        Assert.True(SignatureService.Verify(content, signed.SignatureBase64, signed.PublicKeyPem));
        Assert.False(SignatureService.Verify(content.Replace("положительное", "отрицательное"),
            signed.SignatureBase64, signed.PublicKeyPem));

        // Второй раз используется тот же выданный ключ.
        var again = await service.SignAsync(userId, content);
        Assert.Equal(signed.Thumbprint, again.Thumbprint);
    }

    [Fact]
    public async Task Private_key_is_stored_encrypted()
    {
        await using var db = TestDb.Create(Guid.NewGuid().ToString(), organizationId: null);
        var service = new SignatureService(db, new EphemeralDataProtectionProvider(), TimeProvider.System);

        var key = await service.GetOrIssueKeyAsync(Guid.NewGuid());

        Assert.StartsWith("-----BEGIN PUBLIC KEY-----", key.PublicKeyPem);
        Assert.DoesNotContain("PRIVATE KEY", key.ProtectedPrivateKey);
    }
}
