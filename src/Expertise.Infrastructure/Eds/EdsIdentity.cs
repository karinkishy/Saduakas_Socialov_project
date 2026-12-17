using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Expertise.Infrastructure.Eds;

/// <summary>
/// Данные владельца ключа ЭЦП, прочитанные из сертификата НУЦ РК.
/// </summary>
/// <param name="FullName">ФИО: CN (фамилия и имя) + G (отчество).</param>
/// <param name="Bin">БИН организации (OU=BIN…) — есть только у ключей сотрудников юридических лиц.</param>
public record EdsIdentity(
    string Iin,
    string FullName,
    string? Bin,
    string? OrganizationName,
    string? Email,
    string CertificateSerial,
    string Thumbprint,
    DateTime NotBefore,
    DateTime NotAfter,
    string KeyAlgorithm)
{
    public bool IsLegalEntity => Bin is not null;

    /// <summary>ИИН для журналов и уведомлений: видны только последние 4 цифры.</summary>
    public string MaskedIin => KzIdNumber.Mask(Iin);
}

/// <summary>ИИН и БИН Республики Казахстан: 12 цифр, последняя — контрольная.</summary>
public static class KzIdNumber
{
    private static readonly int[] Weights1 = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
    private static readonly int[] Weights2 = [3, 4, 5, 6, 7, 8, 9, 10, 11, 1, 2];

    public static bool IsValid(string? value) =>
        value is { Length: 12 } && value.All(char.IsAsciiDigit) && ControlDigit(value[..11]) == value[11] - '0';

    /// <summary>Контрольный разряд или -1, если для этих 11 цифр номер не существует.</summary>
    public static int ControlDigit(string first11)
    {
        var digits = first11.Select(c => c - '0').ToArray();
        var sum = digits.Select((d, i) => d * Weights1[i]).Sum() % 11;
        if (sum == 10)
            sum = digits.Select((d, i) => d * Weights2[i]).Sum() % 11;
        return sum == 10 ? -1 : sum;
    }

    /// <summary>Случайный корректный номер с заданным началом (для тестовых ключей).</summary>
    public static string Generate(string prefix)
    {
        while (true)
        {
            var body = prefix + string.Concat(Enumerable.Range(0, 11 - prefix.Length)
                .Select(_ => RandomNumberGenerator.GetInt32(10)));
            var control = ControlDigit(body);
            if (control >= 0)
                return body + control;
        }
    }

    public static string Mask(string? value) =>
        value is { Length: 12 } ? "********" + value[8..] : "—";
}

/// <summary>Разбор сертификата в формате НУЦ РК.</summary>
public static class EdsCertificateParser
{
    public const string OidCommonName = "2.5.4.3";
    public const string OidSurname = "2.5.4.4";
    public const string OidSerialNumber = "2.5.4.5";
    public const string OidGivenName = "2.5.4.42"; // в сертификатах НУЦ здесь отчество
    public const string OidOrganization = "2.5.4.10";
    public const string OidOrganizationalUnit = "2.5.4.11";
    public const string OidEmail = "1.2.840.113549.1.9.1";
    public const string OidClientAuth = "1.3.6.1.5.5.7.3.2";
    /// <summary>emailProtection — так НУЦ РК помечает ключи ПОДПИСИ (RSA256_…, GOSTKNCA_…).</summary>
    public const string OidSigning = "1.3.6.1.5.5.7.3.4";

    /// <summary>Алгоритмы ГОСТ (Казахстан 1.2.398…, ГОСТ Р 1.2.643…) — средствами .NET не проверяются.</summary>
    public static bool IsGost(X509Certificate2 cert) =>
        cert.PublicKey.Oid.Value is { } oid && (oid.StartsWith("1.2.398.") || oid.StartsWith("1.2.643."));

    public static bool HasClientAuth(X509Certificate2 cert) =>
        cert.Extensions.OfType<X509EnhancedKeyUsageExtension>()
            .Any(e => e.EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>().Any(o => o.Value == OidClientAuth));

    /// <summary>Ключ подписи документов: назначение emailProtection или «неотрекаемость», но не только вход.</summary>
    public static bool IsSigningKey(X509Certificate2 cert)
    {
        var eku = cert.Extensions.OfType<X509EnhancedKeyUsageExtension>()
            .SelectMany(e => e.EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>()).Select(o => o.Value).ToList();
        if (eku.Contains(OidSigning))
            return true;
        var nonRepudiation = cert.Extensions.OfType<X509KeyUsageExtension>()
            .Any(k => k.KeyUsages.HasFlag(X509KeyUsageFlags.NonRepudiation));
        return nonRepudiation && !eku.Contains(OidClientAuth);
    }

    public static EdsIdentity Parse(X509Certificate2 cert)
    {
        var fields = new Dictionary<string, string>();
        foreach (var rdn in cert.SubjectName.EnumerateRelativeDistinguishedNames())
        {
            if (rdn.HasMultipleElements || rdn.GetSingleElementType().Value is not { } oid)
                continue;
            if (rdn.GetSingleElementValue() is { } value)
                fields.TryAdd(oid, value.Trim());
        }

        var serial = fields.GetValueOrDefault(OidSerialNumber) ?? "";
        var iin = serial.StartsWith("IIN", StringComparison.OrdinalIgnoreCase) ? serial[3..] : "";
        var ou = fields.GetValueOrDefault(OidOrganizationalUnit);
        var bin = ou is not null && ou.StartsWith("BIN", StringComparison.OrdinalIgnoreCase) ? ou[3..] : null;

        var nameParts = new List<string>();
        if (fields.GetValueOrDefault(OidCommonName) is { } cn)
            nameParts.AddRange(cn.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        else if (fields.GetValueOrDefault(OidSurname) is { } surname)
            nameParts.Add(surname);
        if (fields.GetValueOrDefault(OidGivenName) is { } patronymic)
            nameParts.Add(patronymic);

        var email = fields.GetValueOrDefault(OidEmail);
        if (string.IsNullOrEmpty(email))
            email = cert.GetNameInfo(X509NameType.EmailName, false);

        return new EdsIdentity(
            iin,
            string.Join(' ', nameParts.Select(TitleCase)),
            bin,
            fields.GetValueOrDefault(OidOrganization),
            string.IsNullOrWhiteSpace(email) ? null : email.ToLowerInvariant(),
            cert.SerialNumber,
            cert.GetCertHashString(HashAlgorithmName.SHA256),
            cert.NotBefore.ToUniversalTime(),
            cert.NotAfter.ToUniversalTime(),
            cert.PublicKey.Oid.FriendlyName ?? cert.PublicKey.Oid.Value ?? "?");
    }

    /// <summary>«ИВАНОВ-ПЕТРОВ» → «Иванов-Петров».</summary>
    private static string TitleCase(string word)
    {
        var ru = CultureInfo.GetCultureInfo("ru-RU");
        return string.Join('-', word.Split('-').Select(p =>
            p.Length == 0 ? p : char.ToUpper(p[0], ru) + p[1..].ToLower(ru)));
    }
}
