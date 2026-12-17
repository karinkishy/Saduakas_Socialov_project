using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Expertise.Infrastructure.Eds;

/// <summary>Кто и каким сертификатом подписал документ.</summary>
public record EdsDocumentSigner(
    EdsIdentity Identity,
    string CertificateSerial,
    string CertificateIssuer,
    DateTime NotBefore,
    DateTime NotAfter,
    string KeyAlgorithm,
    string CertificatePem);

public record EdsDocumentVerification(EdsDocumentSigner? Signer, string? Error)
{
    public bool Ok => Signer is not null;
    public static EdsDocumentVerification Fail(string error) => new(null, error);
}

/// <summary>
/// Проверка ЭЦП документа: CMS (PKCS#7, CAdES-BES), которую NCALayer формирует методом
/// <c>kz.gov.pki.knca.basics.sign</c> с <c>format: "cms"</c>. Подпись открепленная — сами данные
/// (байты PDF) сервер берёт из своего хранилища, а не из браузера, поэтому подменить документ нельзя.
///
/// Проверяется: ровно одна подпись; математика подписи над этими байтами; цепочка до НУЦ РК;
/// срок сертификата на момент подписания; что это ключ ПОДПИСИ (не аутентификации); корректный ИИН.
/// Ключи ГОСТ — через NCANode (<c>Eds:Mode = NcaNode</c>).
/// </summary>
public class EdsDocumentVerifier(
    EdsTrustStore trust,
    IHttpClientFactory http,
    IOptions<EdsOptions> options,
    TimeProvider clock,
    ILogger<EdsDocumentVerifier> logger)
{
    public const int MaxCmsBase64Length = 1_000_000;

    /// <param name="at">Момент, на который проверяется срок сертификата (по умолчанию — сейчас).</param>
    public async Task<EdsDocumentVerification> VerifyDetachedAsync(string? cmsBase64, byte[] data, DateTime? at = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cmsBase64))
            return EdsDocumentVerification.Fail("Подпись не получена. Выберите ключ ЭЦП ещё раз.");
        if (cmsBase64.Length > MaxCmsBase64Length)
            return EdsDocumentVerification.Fail("Слишком большой файл подписи.");

        byte[] raw;
        try
        {
            raw = Convert.FromBase64String(cmsBase64.Trim());
        }
        catch (FormatException)
        {
            return EdsDocumentVerification.Fail("Подпись повреждена (не Base64).");
        }

        var cms = new SignedCms(new ContentInfo(data), detached: true);
        try
        {
            cms.Decode(raw);
        }
        catch (CryptographicException)
        {
            return EdsDocumentVerification.Fail("Подпись не читается: ожидается CMS (PKCS#7) из NCALayer.");
        }

        // NCALayer мог вернуть подпись с вложенными данными — тогда они обязаны совпадать с нашим документом.
        if (!cms.Detached && !cms.ContentInfo.Content.AsSpan().SequenceEqual(data))
            return EdsDocumentVerification.Fail("Подписан другой документ.");
        if (cms.SignerInfos.Count != 1)
            return EdsDocumentVerification.Fail("В файле должна быть ровно одна подпись.");
        if (cms.SignerInfos[0].Certificate is not { } cert)
            return EdsDocumentVerification.Fail("В подписи нет сертификата.");

        var when = at ?? clock.GetUtcNow().UtcDateTime;
        var cryptoError = options.Value.UseNcaNode
            ? await VerifyWithNcaNodeAsync(cmsBase64, data, ct)
            : VerifyLocally(cms, cert, when);
        if (cryptoError is not null)
            return EdsDocumentVerification.Fail(cryptoError);

        if (when < cert.NotBefore.ToUniversalTime() || when > cert.NotAfter.ToUniversalTime())
            return EdsDocumentVerification.Fail($"Сертификат недействителен по сроку: {cert.NotBefore:dd.MM.yyyy} — {cert.NotAfter:dd.MM.yyyy}.");
        if (options.Value.RequireSigningKey && !EdsCertificateParser.IsSigningKey(cert))
            return EdsDocumentVerification.Fail(
                "Выбран ключ аутентификации (AUTH_…). Для подписи документов выберите ключ ПОДПИСИ (RSA256_… или GOSTKNCA_…).");

        var identity = EdsCertificateParser.Parse(cert);
        if (!KzIdNumber.IsValid(identity.Iin))
            return EdsDocumentVerification.Fail("В сертификате нет корректного ИИН владельца.");

        return new EdsDocumentVerification(new EdsDocumentSigner(
            identity,
            cert.SerialNumber,
            cert.GetNameInfo(X509NameType.SimpleName, forIssuer: true),
            cert.NotBefore.ToUniversalTime(),
            cert.NotAfter.ToUniversalTime(),
            identity.KeyAlgorithm,
            cert.ExportCertificatePem()), null);
    }

    private string? VerifyLocally(SignedCms cms, X509Certificate2 cert, DateTime when)
    {
        if (EdsCertificateParser.IsGost(cert))
            return "Ключ ГОСТ проверяется только через сервис NCANode. Администратору: укажите Eds:Mode = NcaNode и Eds:NcaNodeUrl.";
        try
        {
            // Только математика подписи: цепочку строим сами — до корней НУЦ РК, а не системного хранилища.
            cms.CheckSignature(verifySignatureOnly: true);
        }
        catch (CryptographicException ex)
        {
            logger.LogInformation(ex, "CMS-подпись не прошла проверку");
            return "Подпись недействительна: документ изменён или подписан другим ключом.";
        }
        return trust.Validate(cert, when);
    }

    /// <summary>NCANode: <c>POST cms/verify</c> — подпись (в том числе ГОСТ), цепочка и отзыв по OCSP.</summary>
    private async Task<string?> VerifyWithNcaNodeAsync(string cmsBase64, byte[] data, CancellationToken ct)
    {
        try
        {
            var client = http.CreateClient("ncanode");
            using var response = await client.PostAsJsonAsync("cms/verify",
                new { cms = cmsBase64, data = Convert.ToBase64String(data), revocationCheck = new[] { "OCSP" } }, ct);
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
