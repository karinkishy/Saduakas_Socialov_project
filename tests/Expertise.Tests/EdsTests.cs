using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Expertise.Domain.Common;
using Expertise.Domain.Organizations;
using Expertise.Infrastructure.Admin;
using Expertise.Infrastructure.Eds;
using Expertise.Infrastructure.Identity;
using Expertise.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Expertise.Tests;

/// <summary>Учебный УЦ во временной папке + проверяющий сервис, настроенный как на стенде.</summary>
internal sealed class EdsWorld : IDisposable
{
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "eds-tests-" + Guid.NewGuid().ToString("N"));
    public EdsTestCa Ca { get; }
    public EdsChallengeService Challenges { get; }
    public EdsVerifier Verifier { get; }

    public EdsWorld(bool allowTestCa = true)
    {
        Ca = new EdsTestCa(Dir, TimeProvider.System);
        var options = Options.Create(new EdsOptions { AllowTestCa = allowTestCa, TrustedRootsPath = Path.Combine(Dir, "roots") });
        Challenges = new EdsChallengeService(new MemoryCache(new MemoryCacheOptions()), TimeProvider.System, options);
        var http = new ServiceCollection().AddHttpClient().BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        Verifier = new EdsVerifier(Challenges, new EdsTrustStore(options, Ca, Dir), http, options, TimeProvider.System,
            NullLogger<EdsVerifier>.Instance);
    }

    public TestKey Key(string bin = "000000000002", bool auth = true, string name = "Нурланов Арман Серикович") =>
        Ca.Issue(new TestKeyRequest(name, null, bin, "ТОО «Альфа Эксперт»", "arman@alfa.test", null, auth));

    public string SignChallenge(TestKey key, string purpose) => Ca.SignXml(key, Challenges.Create(purpose));

    public void Dispose()
    {
        try { Directory.Delete(Dir, true); } catch (IOException) { }
    }
}

public class KzIdNumberTests
{
    [Theory]
    [InlineData("12345")]
    [InlineData("abcdefghijkl")]
    [InlineData("9001014000071")]
    public void Rejects_malformed_numbers(string value) => Assert.False(KzIdNumber.IsValid(value));

    [Fact]
    public void Generated_numbers_pass_checksum_and_wrong_control_digit_fails()
    {
        for (var i = 0; i < 100; i++)
        {
            var iin = KzIdNumber.Generate("9001014");
            Assert.True(KzIdNumber.IsValid(iin));
            var wrongControl = iin[..11] + (char)('0' + (iin[11] - '0' + 1) % 10);
            Assert.False(KzIdNumber.IsValid(wrongControl));
        }
    }

    [Fact]
    public void Mask_shows_only_last_four_digits() => Assert.Equal("********1234", KzIdNumber.Mask("900101401234"));
}

public class EdsVerifierTests
{
    [Fact]
    public async Task Valid_signature_returns_identity_from_certificate()
    {
        using var w = new EdsWorld();
        var key = w.Key();

        var result = await w.Verifier.VerifyAsync(w.SignChallenge(key, EdsPurpose.Login), EdsPurpose.Login);

        Assert.True(result.Ok, result.Error);
        var id = result.Identity!;
        Assert.Equal("Нурланов Арман Серикович", id.FullName); // CN + отчество из G, регистр исправлен
        Assert.Equal(key.Iin, id.Iin);
        Assert.Equal("000000000002", id.Bin);
        Assert.Equal("ТОО «Альфа Эксперт»", id.OrganizationName);
        Assert.Equal("arman@alfa.test", id.Email);
        Assert.True(id.IsLegalEntity);
    }

    [Fact]
    public async Task Tampered_document_is_rejected()
    {
        using var w = new EdsWorld();
        var signed = w.SignChallenge(w.Key(), EdsPurpose.Login);
        var tampered = signed.Replace("<system>НЦИС-КВЭ</system>", "<system>Другая система</system>");

        var result = await w.Verifier.VerifyAsync(tampered, EdsPurpose.Login);

        Assert.False(result.Ok);
        Assert.Contains("недействительна", result.Error);
    }

    [Fact]
    public async Task Signature_cannot_be_replayed_or_used_for_another_purpose()
    {
        using var w = new EdsWorld();
        var signed = w.SignChallenge(w.Key(), EdsPurpose.Register);

        Assert.False((await w.Verifier.VerifyAsync(signed, EdsPurpose.Login)).Ok);   // регистрационная подпись — не для входа
        Assert.True((await w.Verifier.VerifyAsync(signed, EdsPurpose.Register)).Ok);
        var replay = await w.Verifier.VerifyAsync(signed, EdsPurpose.Register);       // повтор перехваченной подписи
        Assert.False(replay.Ok);
        Assert.Contains("уже использован", replay.Error);
    }

    [Fact]
    public async Task Challenge_not_issued_by_server_is_rejected()
    {
        using var w = new EdsWorld();
        var forged = "<login><purpose>login</purpose><nonce>" + new string('a', 64) + "</nonce></login>";
        var result = await w.Verifier.VerifyAsync(w.Ca.SignXml(w.Key(), forged), EdsPurpose.Login);
        Assert.False(result.Ok);
    }

    [Fact]
    public async Task Certificate_from_unknown_ca_is_rejected()
    {
        using var trusted = new EdsWorld();
        using var stranger = new EdsWorld(); // другой «УЦ» со своим корнем
        var foreignKey = stranger.Key();

        var signed = trusted.Ca.SignXml(foreignKey, trusted.Challenges.Create(EdsPurpose.Login));
        var result = await trusted.Verifier.VerifyAsync(signed, EdsPurpose.Login);

        Assert.False(result.Ok);
        Assert.Contains("неизвестным удостоверяющим центром", result.Error);
    }

    [Fact]
    public async Task Test_ca_is_not_trusted_unless_enabled()
    {
        using var w = new EdsWorld(allowTestCa: false);
        var result = await w.Verifier.VerifyAsync(w.SignChallenge(w.Key(), EdsPurpose.Login), EdsPurpose.Login);
        Assert.False(result.Ok);
        Assert.Contains("корневые сертификаты", result.Error);
    }

    [Fact]
    public async Task Signing_key_instead_of_auth_key_is_rejected()
    {
        using var w = new EdsWorld();
        var result = await w.Verifier.VerifyAsync(w.SignChallenge(w.Key(auth: false), EdsPurpose.Login), EdsPurpose.Login);
        Assert.False(result.Ok);
        Assert.Contains("ключ аутентификации", result.Error);
    }

    [Fact]
    public async Task Document_with_external_entities_is_rejected()
    {
        using var w = new EdsWorld();
        const string xxe = "<?xml version=\"1.0\"?><!DOCTYPE login [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><login>&x;</login>";
        var result = await w.Verifier.VerifyAsync(xxe, EdsPurpose.Login);
        Assert.False(result.Ok);
    }

    [Fact]
    public void Exported_pkcs12_contains_key_and_opens_with_documented_password()
    {
        using var w = new EdsWorld();
        var key = w.Key();
        using var cert = X509CertificateLoader.LoadPkcs12(w.Ca.ExportPkcs12(key), EdsTestCa.PfxPassword);
        Assert.True(cert.HasPrivateKey);
        Assert.Equal(key.Iin, EdsCertificateParser.Parse(cert).Iin);
    }
}

public class EdsAccountTests
{
    private static async Task<EdsIdentity> IdentityAsync(EdsWorld w, string? bin, string name = "Нурланов Арман Серикович")
    {
        var key = w.Ca.Issue(new TestKeyRequest(name, null, bin, bin is null ? null : "ТОО «Омега Строй»", null, null));
        return (await w.Verifier.VerifyAsync(w.SignChallenge(key, EdsPurpose.Register), EdsPurpose.Register)).Identity!;
    }

    [Fact]
    public async Task Unknown_bin_registers_new_customer_organization_with_active_user()
    {
        await using var world = await IdentityWorld.CreateAsync();
        using var w = new EdsWorld();
        var id = await IdentityAsync(w, KzIdNumber.Generate("2401404"));

        await using var sp = world.System();
        var service = sp.GetRequiredService<EdsAccountService>();
        Assert.Equal(EdsRegistrationKind.NewCustomerOrganization, (await service.PlanAsync(id)).Kind);

        var result = await service.RegisterAsync(id, "erlan@omega.test", "Omega-123!");
        var users = sp.GetRequiredService<UserManager<AppUser>>();
        var org = await sp.GetRequiredService<AppDbContext>().Organizations.SingleAsync(o => o.Bin == id.Bin);

        Assert.False(result.PendingApproval);
        Assert.Equal(OrganizationType.Customer, org.Type);
        Assert.Equal("ТОО «Омега Строй»", org.Name);
        Assert.Equal([Roles.Customer], await users.GetRolesAsync(result.User));
        Assert.Equal(id.Iin, result.User.Iin);
        Assert.Equal(id.FullName, result.User.FullName);

        // Повторно этим же ключом зарегистрироваться нельзя, а войти — можно.
        Assert.Equal(EdsRegistrationKind.AlreadyRegistered, (await service.PlanAsync(id)).Kind);
        await Assert.ThrowsAsync<DomainException>(() => service.RegisterAsync(id, "other@omega.test", "Omega-123!"));
        Assert.Equal(result.User.Id, (await service.FindForLoginAsync(id))?.Id);
    }

    [Fact]
    public async Task Employee_of_expert_organization_waits_for_admin_approval()
    {
        await using var world = await IdentityWorld.CreateAsync();
        using var w = new EdsWorld();
        var id = await IdentityAsync(w, world.Alfa.Bin);

        Guid userId;
        await using (var sp = world.System())
        {
            var result = await sp.GetRequiredService<EdsAccountService>().RegisterAsync(id, "arman@alfa.test", "Arman-123!");
            await sp.GetRequiredService<AppDbContext>().SaveChangesAsync(); // уведомление администратору
            Assert.True(result.PendingApproval);
            Assert.Empty(await sp.GetRequiredService<UserManager<AppUser>>().GetRolesAsync(result.User));
            userId = result.User.Id;

            var notified = await sp.GetRequiredService<AppDbContext>().Notifications.IgnoreQueryFilters()
                .Where(n => n.Title.Contains("Заявка")).Select(n => n.UserId).ToListAsync();
            Assert.Equal([world.Users["admin"].Id], notified);
        }

        await using var asAdmin = world.As("admin");
        var admin = asAdmin.GetRequiredService<OrganizationAdminService>();
        Assert.DoesNotContain(await admin.ListStaffAsync(), s => s.Id == userId);
        Assert.Single(await admin.ListRegistrationRequestsAsync());

        await Assert.ThrowsAsync<DomainException>(() => admin.ApproveRegistrationAsync(userId, [Roles.Customer]));
        await admin.ApproveRegistrationAsync(userId, [Roles.Expert]);

        Assert.Empty(await admin.ListRegistrationRequestsAsync());
        var staff = Assert.Single(await admin.ListStaffAsync(), s => s.Id == userId);
        Assert.Equal([Roles.Expert], staff.Roles);
    }

    [Fact]
    public async Task Individual_key_cannot_register()
    {
        await using var world = await IdentityWorld.CreateAsync();
        using var w = new EdsWorld();
        var id = await IdentityAsync(w, bin: null);

        await using var sp = world.System();
        var service = sp.GetRequiredService<EdsAccountService>();
        Assert.Equal(EdsRegistrationKind.NotLegalEntity, (await service.PlanAsync(id)).Kind);
        await Assert.ThrowsAsync<DomainException>(() => service.RegisterAsync(id, "anna@mail.test", "Anna-123!"));
    }

    [Fact]
    public async Task Key_binds_only_to_account_of_the_same_organization()
    {
        await using var world = await IdentityWorld.CreateAsync();
        using var w = new EdsWorld();
        var alfaKey = await IdentityAsync(w, world.Alfa.Bin, "Руководитель Альфа");
        var betaKey = await IdentityAsync(w, world.Beta.Bin, "Руководитель Альфа");

        await using var sp = world.System();
        var service = sp.GetRequiredService<EdsAccountService>();
        var lead = await sp.GetRequiredService<UserManager<AppUser>>().FindByIdAsync(world.Users["lead"].Id.ToString());

        var foreign = await Assert.ThrowsAsync<DomainException>(() => service.BindAsync(lead!, betaKey));
        Assert.Contains("другой организации", foreign.Message);

        await service.BindAsync(lead!, alfaKey);
        Assert.Equal(lead!.Id, (await service.FindForLoginAsync(alfaKey))?.Id);
        Assert.Null(await service.FindForLoginAsync(betaKey));
    }
}
