using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Expertise.Infrastructure.Persistence;

namespace Expertise.Infrastructure.Signing;

/// <summary>
/// Ключ электронной подписи пользователя, выданный учебным «удостоверяющим центром».
/// Закрытый ключ хранится зашифрованным (ASP.NET Data Protection).
/// </summary>
public class UserSigningKey
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid UserId { get; set; }
    public required string PublicKeyPem { get; set; }
    public required string ProtectedPrivateKey { get; set; }
    public required string Thumbprint { get; set; }
    public DateTime IssuedAt { get; set; }
    public DateTime ValidTo { get; set; }
    public bool IsRevoked { get; set; }
}

public record SignatureResult(string SignatureBase64, string PublicKeyPem, string Thumbprint);

/// <param name="SignatureValid">Подпись математически верна и поставлена под текущий хеш.</param>
/// <param name="KeyIssuedToSigner">Открытый ключ действительно выдан этому пользователю.</param>
public record SignatureCheck(Guid SignatureId, bool SignatureValid, bool KeyIssuedToSigner)
{
    public bool IsOk => SignatureValid && KeyIssuedToSigner;
}

public record ConclusionVerification(bool HasContent, bool HashMatches, IReadOnlyList<SignatureCheck> Signatures)
{
    public bool IsValid => HasContent && HashMatches && Signatures.Count > 0 && Signatures.All(s => s.IsOk);
}

/// <summary>
/// Имитация ЭЦП для учебного стенда: RSA-2048, подпись PKCS#1 v1.5 над SHA-256.
///
/// В реальной системе (РК) закрытый ключ никогда не попадает на сервер: подпись ставится
/// в браузере через NCALayer ключом с токена или из файла, выданного НУЦ РК, а сервер только
/// проверяет её (например, NCANode / Kalkan SDK). Здесь ключ хранится на сервере,
/// а «PIN» заменяет повторный ввод пароля пользователя. Формат хранения подписи
/// (хеш + подпись + открытый ключ) от этого не меняется.
/// </summary>
public class SignatureService(AppDbContext db, IDataProtectionProvider dataProtection, TimeProvider clock,
    Eds.EdsDocumentVerifier? edsVerifier = null)
{
    private readonly IDataProtector _protector = dataProtection.CreateProtector("Expertise.SigningKeys.v1");

    public static string Sha256Hex(string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    /// <summary>Действующий ключ пользователя; если его нет — выпускается новый на год.</summary>
    public async Task<UserSigningKey> GetOrIssueKeyAsync(Guid userId, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var key = await db.UserSigningKeys
            .Where(k => k.UserId == userId && !k.IsRevoked && k.ValidTo > now)
            .OrderByDescending(k => k.IssuedAt)
            .FirstOrDefaultAsync(ct);
        // Проверяем ещё раз в памяти: ключ мог быть отозван в этом же запросе, но ещё не сохранён.
        if (key is { IsRevoked: false })
            return key;

        using var rsa = RSA.Create(2048);
        var publicPem = rsa.ExportSubjectPublicKeyInfoPem();
        key = new UserSigningKey
        {
            UserId = userId,
            PublicKeyPem = publicPem,
            ProtectedPrivateKey = _protector.Protect(rsa.ExportPkcs8PrivateKeyPem()),
            Thumbprint = Thumbprint(publicPem),
            IssuedAt = now,
            ValidTo = now.AddYears(1)
        };
        db.UserSigningKeys.Add(key);
        return key;
    }

    /// <summary>Подписать содержимое ключом пользователя.</summary>
    public async Task<SignatureResult> SignAsync(Guid userId, string content, CancellationToken ct = default)
    {
        var key = await GetOrIssueKeyAsync(userId, ct);
        string privatePem;
        try
        {
            privatePem = _protector.Unprotect(key.ProtectedPrivateKey);
        }
        catch (CryptographicException)
        {
            // Ключи Data Protection утеряны (например, удалили App_Data) — старый ключ
            // расшифровать нельзя. Отзываем его и выпускаем новый, как при утере токена.
            key.IsRevoked = true;
            key = await GetOrIssueKeyAsync(userId, ct);
            privatePem = _protector.Unprotect(key.ProtectedPrivateKey);
        }

        using var rsa = RSA.Create();
        rsa.ImportFromPem(privatePem);
        var signature = rsa.SignData(Encoding.UTF8.GetBytes(content), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return new SignatureResult(Convert.ToBase64String(signature), key.PublicKeyPem, key.Thumbprint);
    }

    /// <summary>Проверить подпись по открытому ключу. Для проверки закрытый ключ не нужен.</summary>
    public static bool Verify(string content, string signatureBase64, string publicKeyPem)
    {
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(publicKeyPem);
            return rsa.VerifyData(Encoding.UTF8.GetBytes(content), Convert.FromBase64String(signatureBase64),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Полная проверка заключения: совпадает ли хеш снимка с сохранённым, верна ли каждая подпись
    /// и выдан ли ключ подписи учебным «удостоверяющим центром» именно этому пользователю.
    /// </summary>
    public async Task<ConclusionVerification> VerifyAsync(Domain.Conclusions.Conclusion conclusion,
        CancellationToken ct = default)
    {
        if (conclusion.ContentSnapshot is null || conclusion.ContentSha256 is null)
            return new ConclusionVerification(false, false, []);

        var hashOk = Sha256Hex(conclusion.ContentSnapshot) == conclusion.ContentSha256;
        var signerIds = conclusion.Signatures.Select(s => s.SignerUserId).ToList();
        var issued = await db.UserSigningKeys.Where(k => signerIds.Contains(k.UserId))
            .Select(k => new { k.UserId, k.PublicKeyPem }).ToListAsync(ct);

        var results = new List<SignatureCheck>();
        foreach (var s in conclusion.Signatures)
        {
            if (s.Method == Domain.Conclusions.SignatureMethod.Eds)
            {
                // ЭЦП: CMS над байтами снимка, сертификат того же человека (ИИН), цепочка до УЦ на момент подписания.
                var r = edsVerifier is null
                    ? new Eds.EdsDocumentVerification(null, "проверка ЭЦП не настроена")
                    : await edsVerifier.VerifyDetachedAsync(s.CmsBase64, Encoding.UTF8.GetBytes(conclusion.ContentSnapshot), s.SignedAt, ct);
                results.Add(new SignatureCheck(s.Id, r.Ok && s.SignedSha256 == conclusion.ContentSha256,
                    r.Ok && r.Signer!.Identity.Iin == s.SignerIin));
                continue;
            }
            results.Add(new SignatureCheck(
                s.Id,
                s.SignedSha256 == conclusion.ContentSha256 && Verify(conclusion.ContentSnapshot, s.SignatureBase64, s.PublicKeyPem),
                issued.Any(k => k.UserId == s.SignerUserId && k.PublicKeyPem == s.PublicKeyPem)));
        }

        return new ConclusionVerification(true, hashOk, results);
    }

    /// <summary>Отпечаток ключа: первые 20 байт SHA-256 открытого ключа, группами по 4 символа.</summary>
    public static string Thumbprint(string publicKeyPem)
    {
        var hex = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(publicKeyPem)))[..40];
        return string.Join(' ', Enumerable.Range(0, 10).Select(i => hex.Substring(i * 4, 4)));
    }
}
