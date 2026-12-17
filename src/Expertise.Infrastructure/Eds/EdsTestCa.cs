using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Expertise.Infrastructure.Eds;

public record TestKeyRequest(string FullName, string? Iin, string? Bin, string? Organization, string? Email, string? Label,
    bool AuthKey = true);

/// <summary>Тестовый ключ: сертификат в формате НУЦ РК, выданный учебным УЦ.</summary>
public record TestKey(string Id, string Label, string FullName, string Iin, string? Bin, string? Organization,
    string? Email, bool AuthKey, string CertPem, string KeyPem, DateTime CreatedAt);

/// <summary>
/// Учебный удостоверяющий центр — ТОЛЬКО для разработки и защиты проекта без настоящих ключей НУЦ РК.
/// Выпускает RSA-сертификаты со структурой как у НУЦ (CN, SURNAME, SERIALNUMBER=IIN…, O, OU=BIN…),
/// которые можно загрузить в NCALayer (.p12) или использовать во встроенном эмуляторе подписи.
/// </summary>
public class EdsTestCa(string directory, TimeProvider clock)
{
    public const string PfxPassword = "Qwerty12";
    private const string RootSubject = "CN=Учебный УЦ НЦИС-КВЭ (тестовый), O=НЦИС-КВЭ, C=KZ";

    private readonly Lock _gate = new();
    private X509Certificate2? _root;
    private string? _rootKeyPem;

    private string KeysDir => Path.Combine(directory, "keys");

    public X509Certificate2 Root
    {
        get
        {
            EnsureRoot();
            return _root!;
        }
    }

    public string RootPem => Root.ExportCertificatePem();

    private void EnsureRoot()
    {
        lock (_gate)
        {
            if (_root is not null)
                return;
            var certFile = Path.Combine(directory, "ca.crt");
            var keyFile = Path.Combine(directory, "ca.key");
            if (File.Exists(certFile) && File.Exists(keyFile))
            {
                _root = X509CertificateLoader.LoadCertificate(File.ReadAllBytes(certFile));
                _rootKeyPem = File.ReadAllText(keyFile);
                return;
            }

            Directory.CreateDirectory(directory);
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest(RootSubject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
            var now = clock.GetUtcNow();
            using var created = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));

            _rootKeyPem = rsa.ExportPkcs8PrivateKeyPem();
            File.WriteAllText(certFile, created.ExportCertificatePem());
            File.WriteAllText(keyFile, _rootKeyPem);
            _root = X509CertificateLoader.LoadCertificate(created.RawData);
        }
    }

    public TestKey Issue(TestKeyRequest request)
    {
        EnsureRoot();
        var parts = request.FullName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            throw new ArgumentException("Укажите хотя бы фамилию и имя.");
        var iin = string.IsNullOrWhiteSpace(request.Iin) ? KzIdNumber.Generate("9001014") : request.Iin.Trim();
        var bin = string.IsNullOrWhiteSpace(request.Bin) ? null : request.Bin.Trim();

        var dn = new X500DistinguishedNameBuilder();
        dn.AddCommonName($"{parts[0]} {parts[1]}".ToUpperInvariant());
        dn.Add(EdsCertificateParser.OidSurname, parts[0].ToUpperInvariant(), UniversalTagNumber.UTF8String);
        dn.Add(EdsCertificateParser.OidSerialNumber, "IIN" + iin, UniversalTagNumber.PrintableString);
        dn.AddCountryOrRegion("KZ");
        if (parts.Length > 2)
            dn.Add(EdsCertificateParser.OidGivenName, string.Join(' ', parts[2..]).ToUpperInvariant(), UniversalTagNumber.UTF8String);
        if (!string.IsNullOrWhiteSpace(request.Organization))
            dn.AddOrganizationName(request.Organization.Trim());
        if (bin is not null)
            dn.AddOrganizationalUnitName("BIN" + bin);
        if (!string.IsNullOrWhiteSpace(request.Email))
            dn.AddEmailAddress(request.Email.Trim());

        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(dn.Build(), rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        var usages = new OidCollection
        {
            // Как у НУЦ РК: ключ аутентификации (clientAuth) или ключ подписи; юр. лицо 1.2.398.3.3.4.1.2, физ. лицо …1.1.
            new Oid(request.AuthKey ? EdsCertificateParser.OidClientAuth : "1.3.6.1.5.5.7.3.4"),
            new Oid(bin is null ? "1.2.398.3.3.4.1.1" : "1.2.398.3.3.4.1.2")
        };
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usages, false));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(_root!, true, false));

        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        var now = clock.GetUtcNow();
        using var caKey = RSA.Create();
        caKey.ImportFromPem(_rootKeyPem);
        using var cert = req.Create(_root!.SubjectName, X509SignatureGenerator.CreateForRSA(caKey, RSASignaturePadding.Pkcs1),
            now.AddHours(-1), now.AddYears(1), serial);

        var key = new TestKey(
            Guid.NewGuid().ToString("N")[..12],
            string.IsNullOrWhiteSpace(request.Label) ? request.FullName : request.Label.Trim(),
            request.FullName.Trim(), iin, bin, request.Organization?.Trim(), request.Email?.Trim(), request.AuthKey,
            cert.ExportCertificatePem(), rsa.ExportPkcs8PrivateKeyPem(), now.UtcDateTime);

        Directory.CreateDirectory(KeysDir);
        File.WriteAllText(Path.Combine(KeysDir, key.Id + ".json"), JsonSerializer.Serialize(key));
        return key;
    }

    public IReadOnlyList<TestKey> List() =>
        !Directory.Exists(KeysDir)
            ? []
            : Directory.EnumerateFiles(KeysDir, "*.json")
                .Select(f => JsonSerializer.Deserialize<TestKey>(File.ReadAllText(f))!)
                .OrderBy(k => k.CreatedAt).ToList();

    public TestKey? Get(string id) =>
        id.All(char.IsAsciiLetterOrDigit) && File.Exists(Path.Combine(KeysDir, id + ".json"))
            ? JsonSerializer.Deserialize<TestKey>(File.ReadAllText(Path.Combine(KeysDir, id + ".json")))
            : null;

    public bool Delete(string id)
    {
        if (Get(id) is null)
            return false;
        File.Delete(Path.Combine(KeysDir, id + ".json"));
        return true;
    }

    /// <summary>Эмулятор NCALayer: подписывает XML так же, как NCALayer подписал бы его этим ключом.</summary>
    public string SignXml(TestKey key, string xml)
    {
        using var cert = X509CertificateLoader.LoadCertificate(PemToDer(key.CertPem));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(key.KeyPem);
        return EdsXmlSigner.Sign(xml, cert, rsa);
    }

    /// <summary>
    /// Эмулятор NCALayer для документов: открепленная CMS-подпись (как <c>basics.sign</c> с format "cms",
    /// encapsulate=false): SHA-256, сертификат подписанта и время подписания в подписанных атрибутах.
    /// </summary>
    public byte[] SignCms(TestKey key, byte[] data)
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(key.KeyPem);
        using var cert = X509CertificateLoader.LoadCertificate(PemToDer(key.CertPem));
        using var withKey = cert.CopyWithPrivateKey(rsa);
        var cms = new System.Security.Cryptography.Pkcs.SignedCms(new System.Security.Cryptography.Pkcs.ContentInfo(data), detached: true);
        var signer = new System.Security.Cryptography.Pkcs.CmsSigner(
            System.Security.Cryptography.Pkcs.SubjectIdentifierType.IssuerAndSerialNumber, withKey)
        {
            DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"), // SHA-256
            IncludeOption = X509IncludeOption.EndCertOnly
        };
        signer.SignedAttributes.Add(new System.Security.Cryptography.Pkcs.Pkcs9SigningTime(clock.GetUtcNow().UtcDateTime));
        cms.ComputeSignature(signer);
        return cms.Encode();
    }

    /// <summary>Контейнер PKCS#12 (.p12) для загрузки ключа в настоящий NCALayer.</summary>
    public byte[] ExportPkcs12(TestKey key)
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(key.KeyPem);
        using var cert = X509CertificateLoader.LoadCertificate(PemToDer(key.CertPem));
        using var withKey = cert.CopyWithPrivateKey(rsa);
        return withKey.ExportPkcs12(
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 10_000), PfxPassword);
    }

    private static byte[] PemToDer(string pem) =>
        PemEncoding.TryFind(pem, out var fields)
            ? Convert.FromBase64String(pem[fields.Base64Data])
            : throw new CryptographicException("Некорректный PEM.");

    public const string AlfaSigningLabel = "Сериков Т.А. — ключ ПОДПИСИ (Альфа Эксперт, подпись договоров)";
    public const string CustomerSigningLabel = "Ахметова Д.М. — ключ ПОДПИСИ (Демо Заказчик, подпись договоров)";

    /// <summary>Ключи ПОДПИСИ для договоров и заключений — добавляются и в уже существующий набор.</summary>
    public void EnsureSigningDemoKeys(IEnumerable<(string Bin, string Name)> organizations)
    {
        var orgs = organizations.ToList();
        var existing = List();
        var alfa = orgs.FirstOrDefault(o => o.Name.Contains("Альфа"));
        var customer = orgs.FirstOrDefault(o => o.Name.Contains("Заказчик"));
        if (alfa != default && existing.All(k => k.Label != AlfaSigningLabel))
        {
            var iin = existing.FirstOrDefault(k => k.FullName.StartsWith("Сериков"))?.Iin;
            Issue(new TestKeyRequest("Сериков Тимур Аскарович", iin, alfa.Bin, alfa.Name, null, AlfaSigningLabel, AuthKey: false));
        }
        if (customer != default && existing.All(k => k.Label != CustomerSigningLabel))
        {
            var iin = existing.FirstOrDefault(k => k.FullName.StartsWith("Ахметова"))?.Iin;
            Issue(new TestKeyRequest("Ахметова Дана Маратовна", iin, customer.Bin, customer.Name, "dana@zakazchik.test",
                CustomerSigningLabel, AuthKey: false));
        }
    }

    /// <summary>Набор ключей для демонстрации, если ни одного ещё нет.</summary>
    public void EnsureDemoKeys(IEnumerable<(string Bin, string Name)> organizations)
    {
        if (List().Count > 0)
            return;
        var orgs = organizations.ToList();
        var alfa = orgs.FirstOrDefault(o => o.Name.Contains("Альфа"));
        var customer = orgs.FirstOrDefault(o => o.Name.Contains("Заказчик"));

        if (alfa != default)
            Issue(new TestKeyRequest("Нурланов Арман Серикович", null, alfa.Bin, alfa.Name, "arman@alfa.test",
                "Новый сотрудник Альфы (заявка на одобрение)"));
        if (customer != default)
            Issue(new TestKeyRequest("Ахметова Дана Маратовна", null, customer.Bin, customer.Name, "dana@zakazchik.test",
                "Сотрудник Демо Заказчика (сразу активен)"));
        Issue(new TestKeyRequest("Омаров Ерлан Болатович", null, KzIdNumber.Generate("2401404"), "ТОО «Омега Строй»",
            "erlan@omega.test", "Новый заказчик — ТОО «Омега Строй»"));
        Issue(new TestKeyRequest("Иванова Анна Петровна", null, null, null, "anna@mail.test",
            "Физическое лицо (без БИН) — регистрация запрещена"));
        if (alfa != default)
            Issue(new TestKeyRequest("Руководитель Альфа", null, alfa.Bin, alfa.Name, null,
                "Ключ для привязки к lead@alfa.test"));
        Issue(new TestKeyRequest("Сериков Тимур Аскарович", null, alfa == default ? null : alfa.Bin, alfa.Name,
            null, "Ключ ПОДПИСИ (не аутентификации) — будет отклонён", AuthKey: false));
    }
}
