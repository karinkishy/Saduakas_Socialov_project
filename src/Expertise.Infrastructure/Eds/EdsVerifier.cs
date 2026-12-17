using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Expertise.Infrastructure.Eds;

public class EdsOptions
{
    /// <summary>Local — проверка подписи RSA средствами .NET; NcaNode — через сервис NCANode (нужен для ключей ГОСТ).</summary>
    public string Mode { get; set; } = "Local";

    /// <summary>Адрес NCANode, например http://localhost:14579/.</summary>
    public string? NcaNodeUrl { get; set; }

    /// <summary>Папка с корневыми и промежуточными сертификатами НУЦ РК (*.cer, *.crt, *.pem).</summary>
    public string TrustedRootsPath { get; set; } = "App_Data/eds-roots";

    /// <summary>Доверять учебному удостоверяющему центру. Только для разработки!</summary>
    public bool AllowTestCa { get; set; }

    /// <summary>Требовать ключ аутентификации (Extended Key Usage = clientAuth), а не ключ подписи.</summary>
    public bool RequireAuthKey { get; set; } = true;

    /// <summary>Документы подписывать только ключом ПОДПИСИ (RSA256_… / GOSTKNCA_…), не ключом входа.</summary>
    public bool RequireSigningKey { get; set; } = true;

    /// <summary>Проверять отзыв сертификата по сети (OCSP/CRL) в режиме Local.</summary>
    public bool CheckRevocation { get; set; }

    public int ChallengeMinutes { get; set; } = 5;

    public bool UseNcaNode => string.Equals(Mode, "NcaNode", StringComparison.OrdinalIgnoreCase);
}

public static class EdsPurpose
{
    public const string Login = "login";
    public const string Register = "register";
    public const string Bind = "bind";

    public static bool IsKnown(string? purpose) => purpose is Login or Register or Bind;
}

/// <summary>
/// Одноразовый «вызов» для подписи. Сервер выдаёт XML со случайным nonce, пользователь подписывает
/// его ключом в NCALayer, сервер проверяет подпись и гасит nonce — перехваченную подпись нельзя
/// использовать повторно, а подпись для регистрации — для входа.
/// </summary>
public class EdsChallengeService(IMemoryCache cache, TimeProvider clock, IOptions<EdsOptions> options)
{
    private static readonly Lock Gate = new();

    public string Create(string purpose)
    {
        if (!EdsPurpose.IsKnown(purpose))
            throw new ArgumentException("Неизвестное назначение подписи.", nameof(purpose));
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        cache.Set(Key(nonce), purpose, TimeSpan.FromMinutes(options.Value.ChallengeMinutes));
        return new XElement("login",
            new XElement("purpose", purpose),
            new XElement("nonce", nonce),
            new XElement("issuedAt", clock.GetUtcNow().ToString("O")),
            new XElement("system", "НЦИС-КВЭ")).ToString(SaveOptions.DisableFormatting);
    }

    public bool TryConsume(string? nonce, string purpose)
    {
        if (string.IsNullOrEmpty(nonce))
            return false;
        lock (Gate)
        {
            if (!cache.TryGetValue(Key(nonce), out string? stored) || stored != purpose)
                return false;
            cache.Remove(Key(nonce));
            return true;
        }
    }

    private static string Key(string nonce) => "eds-challenge:" + nonce;
}

public record EdsVerification(EdsIdentity? Identity, string? Error)
{
    public bool Ok => Identity is not null;
    public static EdsVerification Fail(string error) => new(null, error);
}

/// <summary>
/// Проверка XML, подписанного в NCALayer: целостность подписи, сертификат (срок, назначение,
/// цепочка до доверенного УЦ), одноразовый nonce. Возвращает данные владельца ключа.
/// </summary>
public class EdsVerifier(
    EdsChallengeService challenges,
    EdsTrustStore trust,
    IHttpClientFactory http,
    IOptions<EdsOptions> options,
    TimeProvider clock,
    ILogger<EdsVerifier> logger)
{
    public const int MaxXmlLength = 200_000;

    public async Task<EdsVerification> VerifyAsync(string? signedXml, string purpose, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(signedXml))
            return EdsVerification.Fail("Подпись не получена. Выберите ключ ЭЦП ещё раз.");
        if (signedXml.Length > MaxXmlLength)
            return EdsVerification.Fail("Слишком большой подписанный документ.");

        // 1. Разбираем XML безопасно: без DTD и внешних ссылок (защита от XXE).
        XmlDocument doc;
        try
        {
            doc = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
            using var reader = XmlReader.Create(new StringReader(signedXml),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            doc.Load(reader);
        }
        catch (XmlException)
        {
            return EdsVerification.Fail("Некорректный формат подписанного документа.");
        }

        var root = doc.DocumentElement;
        if (root?.LocalName != "login")
            return EdsVerification.Fail("Подписан не тот документ.");

        // 2. Ровно одна подпись, прямо в корне, и подписан весь документ (защита от подмены XML).
        var signatures = doc.GetElementsByTagName("Signature", SignedXml.XmlDsigNamespaceUrl);
        if (signatures.Count != 1 || signatures[0] is not XmlElement sigElement || sigElement.ParentNode != root)
            return EdsVerification.Fail("В документе должна быть ровно одна подпись.");

        var signed = new SignedXml(doc);
        try
        {
            signed.LoadXml(sigElement);
        }
        catch (CryptographicException)
        {
            return EdsVerification.Fail("Подпись повреждена.");
        }
        if (signed.SignedInfo?.References.Count != 1 || signed.SignedInfo.References[0] is not Reference { Uri: "" })
            return EdsVerification.Fail("Подпись должна охватывать весь документ.");

        // 3. Сертификат подписанта берём из самой подписи (KeyInfo/X509Data).
        var certNode = sigElement.GetElementsByTagName("X509Certificate", SignedXml.XmlDsigNamespaceUrl);
        if (certNode.Count == 0)
            return EdsVerification.Fail("В подписи нет сертификата.");
        X509Certificate2 cert;
        try
        {
            cert = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(certNode[0]!.InnerText.Trim()));
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return EdsVerification.Fail("Сертификат в подписи не читается.");
        }

        using (cert)
        {
            var purposeInDoc = root["purpose"]?.InnerText;
            if (purposeInDoc != purpose)
                return EdsVerification.Fail("Подпись предназначена для другого действия. Повторите.");

            // 4. Математическая проверка подписи и доверие к сертификату.
            var cryptoError = options.Value.UseNcaNode
                ? await VerifyWithNcaNodeAsync(signedXml, ct)
                : VerifyLocally(signed, cert);
            if (cryptoError is not null)
                return EdsVerification.Fail(cryptoError);

            // 5. Подпись верна — гасим одноразовый nonce (повторно её не используешь).
            if (!challenges.TryConsume(root["nonce"]?.InnerText, purpose))
                return EdsVerification.Fail("Срок действия запроса на подпись истёк или он уже использован. Повторите.");

            var now = clock.GetUtcNow().UtcDateTime;
            if (now < cert.NotBefore.ToUniversalTime() || now > cert.NotAfter.ToUniversalTime())
                return EdsVerification.Fail($"Сертификат недействителен по сроку: {cert.NotBefore:dd.MM.yyyy} — {cert.NotAfter:dd.MM.yyyy}.");
            if (options.Value.RequireAuthKey && !EdsCertificateParser.HasClientAuth(cert))
                return EdsVerification.Fail("Выбран ключ для подписи документов. Для входа и регистрации выберите ключ аутентификации (файл AUTH_…).");

            var identity = EdsCertificateParser.Parse(cert);
            if (!KzIdNumber.IsValid(identity.Iin))
                return EdsVerification.Fail("В сертификате нет корректного ИИН владельца.");
            if (identity.Bin is not null && !(identity.Bin.Length == 12 && identity.Bin.All(char.IsAsciiDigit)))
                return EdsVerification.Fail("В сертификате некорректный БИН организации.");
            return new EdsVerification(identity, null);
        }
    }

    private string? VerifyLocally(SignedXml signed, X509Certificate2 cert)
    {
        if (EdsCertificateParser.IsGost(cert))
            return "Ключ ГОСТ проверяется только через сервис NCANode. Администратору: укажите Eds:Mode = NcaNode и Eds:NcaNodeUrl.";

        using var rsa = cert.GetRSAPublicKey();
        if (rsa is null)
            return "Алгоритм ключа не поддерживается.";
        try
        {
            if (!signed.CheckSignature(rsa))
                return "Подпись недействительна: документ изменён или подписан другим ключом.";
        }
        catch (CryptographicException ex)
        {
            logger.LogWarning(ex, "Ошибка проверки XML-подписи");
            return "Подпись не удалось проверить.";
        }
        return trust.Validate(cert, clock.GetUtcNow().UtcDateTime);
    }

    /// <summary>NCANode проверяет подпись (в том числе ГОСТ), цепочку до НУЦ РК и отзыв по OCSP.</summary>
    private async Task<string?> VerifyWithNcaNodeAsync(string signedXml, CancellationToken ct)
    {
        try
        {
            var client = http.CreateClient("ncanode");
            using var response = await client.PostAsJsonAsync("xml/verify",
                new { xml = signedXml, revocationCheck = new[] { "OCSP" } }, ct);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (json.TryGetProperty("valid", out var valid) && valid.ValueKind == JsonValueKind.True)
                return null;
            var message = json.TryGetProperty("message", out var m) ? m.GetString() : null;
            return "Подпись или сертификат не прошли проверку в NCANode" + (message is null ? "." : $": {message}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogError(ex, "NCANode недоступен");
            return "Сервис проверки ЭЦП (NCANode) недоступен. Попробуйте позже.";
        }
    }
}

/// <summary>Доверенные удостоверяющие центры: сертификаты НУЦ РК из папки и (в разработке) учебный УЦ.</summary>
public class EdsTrustStore
{
    private readonly X509Certificate2Collection _roots = [];
    private readonly X509Certificate2Collection _intermediates = [];
    private readonly bool _checkRevocation;

    public EdsTrustStore(IOptions<EdsOptions> options, EdsTestCa testCa, string contentRootPath)
    {
        var o = options.Value;
        _checkRevocation = o.CheckRevocation;
        var dir = Path.IsPathRooted(o.TrustedRootsPath) ? o.TrustedRootsPath : Path.Combine(contentRootPath, o.TrustedRootsPath);
        if (Directory.Exists(dir))
        {
            foreach (var file in Directory.EnumerateFiles(dir).Where(f => f.EndsWith(".cer") || f.EndsWith(".crt") || f.EndsWith(".pem")))
            {
                try
                {
                    var cert = X509CertificateLoader.LoadCertificateFromFile(file);
                    (cert.SubjectName.RawData.SequenceEqual(cert.IssuerName.RawData) ? _roots : _intermediates).Add(cert);
                }
                catch (CryptographicException)
                {
                    // Не сертификат — пропускаем.
                }
            }
        }
        if (o.AllowTestCa)
            _roots.Add(testCa.Root);
    }

    public int RootCount => _roots.Count;

    /// <summary>null — цепочка построена до доверенного корня; иначе текст ошибки.</summary>
    public string? Validate(X509Certificate2 cert, DateTime now)
    {
        if (_roots.Count == 0)
            return "Не настроены корневые сертификаты удостоверяющего центра (Eds:TrustedRootsPath).";

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(_roots);
        chain.ChainPolicy.ExtraStore.AddRange(_intermediates);
        chain.ChainPolicy.RevocationMode = _checkRevocation ? X509RevocationMode.Online : X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationTime = now.ToLocalTime();
        if (chain.Build(cert))
            return null;

        var reasons = chain.ChainStatus.Select(s => s.Status).ToHashSet();
        if (reasons.Contains(X509ChainStatusFlags.UntrustedRoot) || reasons.Contains(X509ChainStatusFlags.PartialChain))
            return "Сертификат выдан неизвестным удостоверяющим центром.";
        if (reasons.Contains(X509ChainStatusFlags.Revoked))
            return "Сертификат отозван.";
        if (reasons.Contains(X509ChainStatusFlags.NotTimeValid))
            return "Истёк срок действия сертификата.";
        return "Сертификат не прошёл проверку: " + string.Join(", ", reasons);
    }
}

/// <summary>XML-подпись в формате NCALayer (enveloped, RSA-SHA256, сертификат в KeyInfo).</summary>
public static class EdsXmlSigner
{
    public static string Sign(string xml, X509Certificate2 cert, RSA key)
    {
        var doc = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        doc.LoadXml(xml);
        var signed = new SignedXml(doc) { SigningKey = key };
        signed.SignedInfo!.SignatureMethod = SignedXml.XmlDsigRSASHA256Url;
        signed.SignedInfo.CanonicalizationMethod = SignedXml.XmlDsigC14NTransformUrl;
        var reference = new Reference("") { DigestMethod = SignedXml.XmlDsigSHA256Url };
        reference.AddTransform(new XmlDsigEnvelopedSignatureTransform());
        reference.AddTransform(new XmlDsigC14NWithCommentsTransform());
        signed.AddReference(reference);
        var keyInfo = new KeyInfo();
        keyInfo.AddClause(new KeyInfoX509Data(cert));
        signed.KeyInfo = keyInfo;
        signed.ComputeSignature();
        doc.DocumentElement!.AppendChild(doc.ImportNode(signed.GetXml(), true));
        return doc.OuterXml;
    }
}
