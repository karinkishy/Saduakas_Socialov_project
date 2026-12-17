using System.IO.Compression;
using System.Security.Cryptography;
using Expertise.Domain.Common;
using Expertise.Domain.Contracts;
using Expertise.Domain.Projects;
using Expertise.Infrastructure.Contracts;
using Expertise.Infrastructure.Eds;
using Expertise.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Expertise.Tests;

public class ContractLanguageTests
{
    [Theory]
    [InlineData(21, "двадцать один", "жиырма бір")]
    [InlineData(45, "сорок пять", "қырық бес")]
    [InlineData(112, "сто двенадцать", "бір жүз он екі")]
    [InlineData(2001, "две тысячи один", "екі мың бір")]
    [InlineData(11000, "одиннадцать тысяч", "он бір мың")]
    [InlineData(1_500_000, "один миллион пятьсот тысяч", "бір миллион бес жүз мың")]
    [InlineData(3_221_045, "три миллиона двести двадцать одна тысяча сорок пять", "үш миллион екі жүз жиырма бір мың қырық бес")]
    public void Numbers_in_words(long n, string ru, string kk)
    {
        Assert.Equal(ru, MoneyInWords.Russian(n));
        Assert.Equal(kk, MoneyInWords.Kazakh(n));
    }

    [Fact]
    public void Tenge_amount_in_both_languages()
    {
        Assert.Equal("1 500 000 (один миллион пятьсот тысяч) тенге 50 тиын", MoneyInWords.TengeRu(1_500_000.50m));
        Assert.Equal("1 500 000 (бір миллион бес жүз мың) теңге 50 тиын", MoneyInWords.TengeKk(1_500_000.50m));
    }

    [Fact]
    public void Dates()
    {
        var d = new DateOnly(2026, 12, 17);
        Assert.Equal("«17» декабря 2026 г.", ContractDates.Ru(d));
        Assert.Equal("2026 жылғы «17» желтоқсан", ContractDates.Kk(d));
    }

    [Theory]
    [InlineData("ТОО «Альфа Эксперт»", "«Альфа Эксперт» ЖШС")]
    [InlineData("АО «КазСтрой»", "«КазСтрой» АҚ")]
    [InlineData("ИП Иванов", "Иванов ЖК")]
    public void Kazakh_legal_form(string ru, string kk) => Assert.Equal(kk, KazakhHints.OrganizationName(ru));

    [Fact]
    public void Kazakh_address_hint() =>
        Assert.Equal("Астана қ., Кенесары көшесі, 40 үй, 12 кеңсе", KazakhHints.Address("г. Астана, ул. Кенесары, д. 40, офис 12"));

    [Theory]
    [InlineData("Директор", "Иванов Иван Иванович", "директора Иванова Ивана Ивановича")]
    [InlineData("Генеральный директор", "Ахметова Дана Маратовна", "генерального директора Ахметовой Даны Маратовны")]
    [InlineData("Председатель правления", "Сериков Тимур Аскарович", "председателя правления Серикова Тимура Аскаровича")]
    public void Russian_genitive_for_represented_by(string position, string name, string expected) =>
        Assert.Equal(expected, ContractText.RepresentedBy(new ContractParty { HeadPositionRu = position, HeadName = name }));

    [Fact]
    public void Short_name_and_gender()
    {
        Assert.Equal("Т.А. Сериков", RussianCases.ShortName("Сериков Тимур Аскарович"));
        Assert.Equal("действующей", RussianCases.Acting("Ахметова Дана Маратовна"));
        Assert.Equal("действующего", RussianCases.Acting("Сериков Тимур Аскарович"));
    }
}

internal static class ContractSamples
{
    public static Project Project(Guid expertOrg, Guid customerOrg) => new()
    {
        RegistrationNumber = "КВЭ-2026-00001", Name = "Жилой комплекс «Демо-Парк»", ObjectAddress = "г. Астана, ул. Учебная, 1",
        ExpertOrganizationId = expertOrg, CustomerOrganizationId = customerOrg
    };

    public static ContractParty Party(string nameRu, string bin, string head) => new()
    {
        NameRu = nameRu, NameKk = KazakhHints.OrganizationName(nameRu), Bin = bin,
        AddressRu = "г. Астана, ул. Кенесары, д. 40", AddressKk = "Астана қ., Кенесары көшесі, 40 үй",
        HeadName = head, HeadPositionRu = "Директор", HeadPositionKk = "Директор",
        Iik = "KZ12 3456 7890 1234 5678", Bik = "HSBKKZKX", BankName = "АО «Народный Банк Казахстана»"
    };

    public static ContractInput Input(Contract c) => new(1_500_000m, true, 100, 5, 45, "Астана", "",
        Party(c.Executor.NameRu, c.Executor.Bin, "Сериков Тимур Аскарович"),
        Party(c.Customer.NameRu, c.Customer.Bin, "Ахметова Дана Маратовна"));
}

public class ContractDocumentTests
{
    private static Contract Sample(out Project project)
    {
        project = ContractSamples.Project(Guid.NewGuid(), Guid.NewGuid());
        var c = new Contract(project, Guid.NewGuid(), DateTime.UtcNow);
        c.SetParty(ContractPartyRole.Executor, ContractSamples.Party("ТОО «Альфа Эксперт»", "000000000002", "Сериков Тимур Аскарович"));
        c.SetParty(ContractPartyRole.Customer, ContractSamples.Party("ТОО «Демо Заказчик»", "000000000004", "Ахметова Дана Маратовна"));
        c.SetTerms(1_500_000m, true, 100, 5, 45, "Астана", "Астана");
        return c;
    }

    [Fact]
    public void Kazakh_text_goes_first_then_russian_with_same_terms()
    {
        var c = Sample(out var p);
        var texts = ContractText.Build(c, p);
        Assert.Equal([ContractLang.Kk, ContractLang.Ru], texts.Select(t => t.Lang));
        Assert.Contains("«Демо Заказчик» ЖШС", texts[0].Preamble);
        Assert.Contains("бір миллион бес жүз мың", string.Join(" ", texts[0].Sections.SelectMany(s => s.Clauses)));
        Assert.Contains("в лице директора Ахметовой Даны Маратовны, действующей на основании Устава", texts[1].Preamble);
        Assert.Contains("один миллион пятьсот тысяч", string.Join(" ", texts[1].Sections.SelectMany(s => s.Clauses)));
        Assert.Contains("45 (сорок пять) рабочих дней", string.Join(" ", texts[1].Sections.SelectMany(s => s.Clauses)));
        Assert.Equal(texts[0].Sections.Count, texts[1].Sections.Count);
    }

    [Fact]
    public void Pdf_is_generated_with_kazakh_letters()
    {
        var c = Sample(out var p);
        var pdf = ContractPdf.Render(c, p);
        Assert.True(pdf.Length > 5000);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
    }

    [Fact]
    public void Status_flow_freeze_sign_both_and_return_rules()
    {
        var c = Sample(out _);
        c.Freeze(new DateOnly(2026, 12, 17));
        Assert.Throws<DomainException>(() => c.SetTerms(1, true, 100, 5, 45, "Астана", "Астана")); // правка закрыта
        c.AttachFile("abc", "path", 10);

        ContractSignature Sig(ContractPartyRole party, string sha = "abc") => new()
        {
            Party = party, SignerName = "Х", SignerIin = "1", CertificateSerial = "1", CertificateIssuer = "УЦ",
            KeyAlgorithm = "RSA", SignedSha256 = sha, CmsBase64 = "AA=="
        };
        Assert.Throws<DomainException>(() => c.AddSignature(Sig(ContractPartyRole.Executor, "другой"), DateTime.UtcNow));
        Assert.False(c.AddSignature(Sig(ContractPartyRole.Executor), DateTime.UtcNow));
        Assert.Throws<DomainException>(() => c.AddSignature(Sig(ContractPartyRole.Executor), DateTime.UtcNow));

        c.ReturnToDraft("неверный ИИК");
        Assert.Equal(ContractStatus.Draft, c.Status);
        Assert.Equal(2, c.Version);
        Assert.Empty(c.Signatures);
        Assert.Null(c.FileSha256);

        c.Freeze(new DateOnly(2026, 12, 18));
        c.AttachFile("def", "path2", 10);
        c.AddSignature(Sig(ContractPartyRole.Customer, "def"), DateTime.UtcNow);
        Assert.True(c.AddSignature(Sig(ContractPartyRole.Executor, "def"), DateTime.UtcNow));
        Assert.Equal(ContractStatus.Signed, c.Status);
        Assert.Throws<DomainException>(() => c.ReturnToDraft("поздно"));
    }

    [Fact]
    public void Incomplete_requisites_block_freezing()
    {
        var c = Sample(out _);
        var bad = c.Customer.Clone();
        bad.Iik = "123";
        c.SetParty(ContractPartyRole.Customer, bad);
        var ex = Assert.Throws<DomainException>(() => c.Freeze(new DateOnly(2026, 12, 17)));
        Assert.Contains("ИИК", ex.Message);
    }
}

public class ContractSigningTests
{
    private static EdsTestCa Ca => IdentityWorld.SharedCa.Value.Ca;

    private static async Task<(Guid ContractId, Guid ProjectId)> PrepareAsync(IdentityWorld w)
    {
        Project p;
        await using (var sys = w.System())
        {
            var db = sys.GetRequiredService<AppDbContext>();
            p = ContractSamples.Project(w.Alfa.Id, w.Customer.Id);
            db.Projects.Add(p);
            p.Documents.Add(Expertise.Domain.Documents.DocumentFile.CreateFor(p, "ПЗ"));
            p.Submit(DateTime.UtcNow);
            await db.SaveChangesAsync();
        }

        await using var sp = w.As("lead");
        var svc = sp.GetRequiredService<ContractService>();
        var (project, _) = await svc.ForProjectAsync(p.Id);
        var c = await svc.CreateAsync(project!);
        Assert.Equal(w.Alfa.Bin, c.Executor.Bin); // автозаполнение из реестра
        svc.Save(c, ContractSamples.Input(c));
        await svc.FreezeAsync(c, project!);
        await sp.GetRequiredService<AppDbContext>().SaveChangesAsync();
        return (c.Id, p.Id);
    }

    private static async Task<string> SignAsAsync(IdentityWorld w, string user, Guid contractId, TestKey key, bool tamper = false)
    {
        await using var sp = w.As(user);
        var svc = sp.GetRequiredService<ContractService>();
        var (_, c) = (await svc.FindAsync(contractId))!.Value;
        var data = await svc.FileAsync(c);
        if (tamper) data[^10] ^= 0xFF;
        var cms = Convert.ToBase64String(Ca.SignCms(key, data));
        await svc.SignAsync(c, cms, c.FileSha256);
        await sp.GetRequiredService<AppDbContext>().SaveChangesAsync();
        return c.Status.ToString();
    }

    private static TestKey Key(string bin, string name, bool auth = false) =>
        Ca.Issue(new TestKeyRequest(name, null, bin, "ТОО", null, null, auth));

    [Fact]
    public async Task Both_parties_sign_with_eds_and_package_verifies()
    {
        await using var w = await IdentityWorld.CreateAsync();
        var (id, _) = await PrepareAsync(w);

        Assert.Equal("OnSigning", await SignAsAsync(w, "customer", id, Key(w.Customer.Bin, "Ахметова Дана Маратовна")));
        Assert.Equal("Signed", await SignAsAsync(w, "signer", id, Key(w.Alfa.Bin, "Сериков Тимур Аскарович")));

        await using var sp = w.As("customer");
        var svc = sp.GetRequiredService<ContractService>();
        var (p, c) = (await svc.FindAsync(id))!.Value;
        var check = await svc.VerifyAsync(c);
        Assert.True(check.IsValid);
        Assert.Equal(2, check.Signatures.Count);

        using var zip = new ZipArchive(new MemoryStream(await svc.PackageAsync(c, p)));
        Assert.Equal(5, zip.Entries.Count); // PDF, 2 × .cms, лист подписей, README
        var original = zip.Entries.First(e => e.Name.EndsWith(".pdf") && !e.Name.StartsWith("Лист"));
        using var ms = new MemoryStream();
        original.Open().CopyTo(ms);
        Assert.Equal(c.FileSha256, Convert.ToHexStringLower(SHA256.HashData(ms.ToArray())));
    }

    [Fact]
    public async Task Wrong_keys_and_tampered_document_are_rejected()
    {
        await using var w = await IdentityWorld.CreateAsync();
        var (id, _) = await PrepareAsync(w);

        var auth = await Assert.ThrowsAsync<DomainException>(() =>
            SignAsAsync(w, "customer", id, Key(w.Customer.Bin, "Ахметова Дана Маратовна", auth: true)));
        Assert.Contains("ключ аутентификации", auth.Message);

        var foreign = await Assert.ThrowsAsync<DomainException>(() =>
            SignAsAsync(w, "signer", id, Key(w.Customer.Bin, "Чужой Ключ Иванович")));
        Assert.Contains("другой организации", foreign.Message);

        var tampered = await Assert.ThrowsAsync<DomainException>(() =>
            SignAsAsync(w, "customer", id, Key(w.Customer.Bin, "Ахметова Дана Маратовна"), tamper: true));
        Assert.Contains("недействительна", tampered.Message);

        var personal = await Assert.ThrowsAsync<DomainException>(() =>
            SignAsAsync(w, "customer", id, Ca.Issue(new TestKeyRequest("Физлицо Без Бин", null, null, null, null, null, false))));
        Assert.Contains("физического лица", personal.Message);
    }

    [Fact]
    public async Task Rights_and_isolation()
    {
        await using var w = await IdentityWorld.CreateAsync();
        var (id, projectId) = await PrepareAsync(w);

        await using (var sp = w.As("expert"))
        {
            var svc = sp.GetRequiredService<ContractService>();
            var (_, c) = (await svc.FindAsync(id))!.Value;
            Assert.Null(svc.SigningParty(c)); // эксперт не подписывает договор
            Assert.False(svc.CanReturn(c));
        }
        await using (var sp = w.As("betaExpert"))
        {
            var db = sp.GetRequiredService<AppDbContext>();
            Assert.Empty(await db.Contracts.ToListAsync());
            Assert.Null((await sp.GetRequiredService<ContractService>().ForProjectAsync(projectId)).Project);
        }
        await using (var sp = w.As("customer"))
        {
            // Заказчик возвращает на доработку — подписи аннулируются, номер редакции растёт.
            var svc = sp.GetRequiredService<ContractService>();
            var (_, c) = (await svc.FindAsync(id))!.Value;
            await svc.ReturnAsync(c, "Исправьте ИИК");
            await sp.GetRequiredService<AppDbContext>().SaveChangesAsync();
            Assert.Equal(2, c.Version);
        }
    }
}

public class ConclusionEdsTests
{
    [Fact]
    public async Task Eds_signature_on_conclusion_snapshot_is_verified_and_tampering_detected()
    {
        var ca = IdentityWorld.SharedCa.Value.Ca;
        var options = Microsoft.Extensions.Options.Options.Create(new EdsOptions
            { AllowTestCa = true, TrustedRootsPath = Path.Combine(IdentityWorld.SharedCa.Value.Dir, "roots") });
        var http = new ServiceCollection().AddHttpClient().BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        var verifier = new EdsDocumentVerifier(new EdsTrustStore(options, ca, IdentityWorld.SharedCa.Value.Dir), http, options,
            TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<EdsDocumentVerifier>.Instance);

        var key = ca.Issue(new TestKeyRequest("Сериков Тимур Аскарович", null, "000000000002", "ТОО «Альфа Эксперт»", null, null, false));
        var snapshot = System.Text.Encoding.UTF8.GetBytes("{\"result\":\"Положительное\",\"text\":\"Қорытынды\"}");
        var cms = Convert.ToBase64String(ca.SignCms(key, snapshot));

        var ok = await verifier.VerifyDetachedAsync(cms, snapshot);
        Assert.True(ok.Ok, ok.Error);
        Assert.Equal("000000000002", ok.Signer!.Identity.Bin);
        Assert.Contains("BEGIN CERTIFICATE", ok.Signer.CertificatePem);

        snapshot[5] ^= 1;
        Assert.False((await verifier.VerifyDetachedAsync(cms, snapshot)).Ok);
        Assert.False((await verifier.VerifyDetachedAsync("не base64!", snapshot)).Ok);
    }
}
