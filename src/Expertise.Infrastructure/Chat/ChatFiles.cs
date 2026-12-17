using Expertise.Domain.Chat;
using Expertise.Domain.Common;
using Expertise.Infrastructure.Files;

namespace Expertise.Infrastructure.Chat;

/// <summary>Файл из формы. OpenRead при каждом вызове возвращает новый поток с начала файла.</summary>
public record UploadedFile(string FileName, long Length, Func<Stream> OpenRead);

/// <summary>
/// Какие вложения принимает чат. Тип определяет сервер — по расширению и по сигнатуре
/// (первым байтам) файла; Content-Type из браузера не используется. SVG и HTML запрещены:
/// браузер может выполнить в них скрипт.
/// </summary>
public static class ChatFiles
{
    public const long MaxMessageBytes = 200L * 1024 * 1024;
    private const long Mb = 1024 * 1024;

    private record Rule(AttachmentKind Kind, string ContentType, long MaxBytes, Func<byte[], int, bool> Signature);

    private static bool StartsWith(byte[] h, int n, params byte[] sig) => n >= sig.Length && h.AsSpan(0, sig.Length).SequenceEqual(sig);
    private static bool At(byte[] h, int n, int offset, string ascii) =>
        n >= offset + ascii.Length && h.AsSpan(offset, ascii.Length).SequenceEqual(System.Text.Encoding.ASCII.GetBytes(ascii));
    private static bool IsText(byte[] h, int n) => !h.AsSpan(0, n).Contains((byte)0);

    private static readonly Rule Jpeg = new(AttachmentKind.Image, "image/jpeg", 15 * Mb, (h, n) => StartsWith(h, n, 0xFF, 0xD8, 0xFF));
    private static readonly Rule Zip = new(AttachmentKind.File, "application/zip", 50 * Mb, (h, n) => At(h, n, 0, "PK\u0003\u0004") || At(h, n, 0, "PK\u0005\u0006"));
    private static readonly Rule Mp4 = new(AttachmentKind.Video, "video/mp4", 100 * Mb, (h, n) => At(h, n, 4, "ftyp"));

    private static readonly Dictionary<string, Rule> Rules = new()
    {
        [".jpg"] = Jpeg,
        [".jpeg"] = Jpeg,
        [".png"] = new(AttachmentKind.Image, "image/png", 15 * Mb, (h, n) => StartsWith(h, n, 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A)),
        [".webp"] = new(AttachmentKind.Image, "image/webp", 15 * Mb, (h, n) => At(h, n, 0, "RIFF") && At(h, n, 8, "WEBP")),
        [".gif"] = new(AttachmentKind.Gif, "image/gif", 15 * Mb, (h, n) => At(h, n, 0, "GIF87a") || At(h, n, 0, "GIF89a")),
        [".mp4"] = Mp4,
        [".m4v"] = Mp4,
        [".mov"] = new(AttachmentKind.Video, "video/quicktime", 100 * Mb, (h, n) => At(h, n, 4, "ftyp") || At(h, n, 4, "moov") || At(h, n, 4, "wide")),
        [".webm"] = new(AttachmentKind.Video, "video/webm", 100 * Mb, (h, n) => StartsWith(h, n, 0x1A, 0x45, 0xDF, 0xA3)),
        [".pdf"] = new(AttachmentKind.File, "application/pdf", 50 * Mb, (h, n) => At(h, n, 0, "%PDF-")),
        [".docx"] = Zip with { ContentType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document" },
        [".xlsx"] = Zip with { ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" },
        [".zip"] = Zip,
        [".dwg"] = new(AttachmentKind.File, "application/acad", 50 * Mb, (h, n) => At(h, n, 0, "AC10")),
        [".txt"] = new(AttachmentKind.File, "text/plain; charset=utf-8", 10 * Mb, IsText),
        [".log"] = new(AttachmentKind.File, "text/plain; charset=utf-8", 10 * Mb, IsText),
        [".csv"] = new(AttachmentKind.File, "text/csv; charset=utf-8", 10 * Mb, IsText),
    };

    /// <summary>Значение для атрибута accept у поля выбора файлов.</summary>
    public static string Accept => string.Join(',', Rules.Keys);

    public static string Describe =>
        "фото (JPG, PNG, WebP) и GIF — до 15 МБ, видео (MP4, MOV, WebM) — до 100 МБ, " +
        "документы (PDF, DOCX, XLSX, ZIP, DWG) — до 50 МБ, текст и логи (TXT, LOG, CSV) — до 10 МБ";

    /// <summary>Проверяет файл и возвращает его вид и Content-Type, иначе — DomainException с понятной причиной.</summary>
    public static async Task<(AttachmentKind Kind, string ContentType)> CheckAsync(UploadedFile file, IAntivirusScanner antivirus,
        CancellationToken ct = default)
    {
        var name = Path.GetFileName(file.FileName);
        var ext = Path.GetExtension(name).ToLowerInvariant();
        if (!Rules.TryGetValue(ext, out var rule))
            throw new DomainException($"«{name}»: формат {(ext == "" ? "без расширения" : ext)} не поддерживается. Можно: {Describe}.");
        if (file.Length == 0)
            throw new DomainException($"«{name}»: файл пустой.");
        if (file.Length > rule.MaxBytes)
            throw new DomainException($"«{name}»: файл больше {rule.MaxBytes / Mb} МБ.");

        var header = new byte[4096];
        int read;
        await using (var s = file.OpenRead())
            read = await s.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct);
        if (!rule.Signature(header, read))
            throw new DomainException($"«{name}»: содержимое не соответствует расширению {ext}.");

        await using (var s = file.OpenRead())
            if (!await antivirus.IsCleanAsync(s, ct))
                throw new DomainException($"«{name}»: антивирусная проверка не пройдена.");

        return (rule.Kind, rule.ContentType);
    }

    public static string SafeFileName(string fileName)
    {
        var name = Path.GetFileName(fileName).Trim();
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return name.Length > 200 ? name[..150] + Path.GetExtension(name) : name;
    }

    public static string HumanSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} Б",
        < Mb => $"{bytes / 1024.0:0.#} КБ",
        _ => $"{bytes / (double)Mb:0.#} МБ"
    };
}
