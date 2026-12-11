using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace Expertise.Infrastructure.Files;

public class FileStorageOptions
{
    public string RootPath { get; set; } = "App_Data/files";
    public int MaxFileSizeMb { get; set; } = 100;
}

public record StoredFile(string Sha256, long SizeBytes, string StoragePath);

public interface IFileStorage
{
    Task<StoredFile> SaveAsync(Stream content, CancellationToken ct = default);
    Stream OpenRead(string storagePath);
}

/// <summary>
/// Хранилище файлов на локальном диске. Имя файла = его SHA-256 (content-addressed storage):
/// одинаковые файлы хранятся один раз, а изменить файл «незаметно» нельзя — изменится имя.
/// </summary>
public class LocalFileStorage(string rootPath) : IFileStorage
{
    public async Task<StoredFile> SaveAsync(Stream content, CancellationToken ct = default)
    {
        var tempDir = Path.Combine(rootPath, "tmp");
        Directory.CreateDirectory(tempDir);
        var tempPath = Path.Combine(tempDir, $"{Guid.NewGuid():N}.part");

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long size = 0;
        await using (var output = File.Create(tempPath))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await content.ReadAsync(buffer, ct)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                size += read;
            }
        }

        var sha = Convert.ToHexStringLower(hash.GetHashAndReset());
        var relativePath = Path.Combine(sha[..2], sha[2..4], sha);
        var fullPath = Path.Combine(rootPath, relativePath);

        if (File.Exists(fullPath))
        {
            File.Delete(tempPath); // такой файл уже есть — дубликат не храним
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.Move(tempPath, fullPath);
        }

        return new StoredFile(sha, size, relativePath);
    }

    public Stream OpenRead(string storagePath)
    {
        var fullPath = Path.GetFullPath(Path.Combine(rootPath, storagePath));
        if (!fullPath.StartsWith(Path.GetFullPath(rootPath), StringComparison.Ordinal))
            throw new InvalidOperationException("Недопустимый путь к файлу.");
        return File.OpenRead(fullPath);
    }
}

public interface IAntivirusScanner
{
    Task<bool> IsCleanAsync(Stream content, CancellationToken ct = default);
}

/// <summary>
/// Заглушка антивируса для учебного проекта: «находит вирус», если в начале файла
/// есть стандартная тестовая сигнатура EICAR. В реальной системе здесь был бы ClamAV.
/// </summary>
public class EicarStubScanner : IAntivirusScanner
{
    private static readonly byte[] Marker = Encoding.ASCII.GetBytes("EICAR-STANDARD-ANTIVIRUS-TEST-FILE");

    public async Task<bool> IsCleanAsync(Stream content, CancellationToken ct = default)
    {
        var buffer = new byte[256];
        var read = await content.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        return buffer.AsSpan(0, read).IndexOf(Marker) < 0;
    }
}

public record FileCheckResult(bool IsValid, string? Error)
{
    public static readonly FileCheckResult Ok = new(true, null);
    public static FileCheckResult Fail(string error) => new(false, error);
}

/// <summary>Проверка загружаемого файла: размер, формат, сигнатура, «антивирус» (п. 5.1 ТЗ).</summary>
public class FileValidator(IOptions<FileStorageOptions> options, IAntivirusScanner antivirus)
{
    public static readonly string[] AllowedExtensions =
        [".pdf", ".docx", ".xlsx", ".dwg", ".zip", ".jpg", ".png", ".txt"];

    private static readonly byte[] PdfSignature = "%PDF-"u8.ToArray();

    /// <param name="content">Поток должен поддерживать перемотку (Seek).</param>
    public async Task<FileCheckResult> CheckAsync(string fileName, long length, Stream content,
        CancellationToken ct = default)
    {
        if (length == 0)
            return FileCheckResult.Fail("Файл пустой.");

        var maxBytes = options.Value.MaxFileSizeMb * 1024L * 1024L;
        if (length > maxBytes)
            return FileCheckResult.Fail($"Файл больше {options.Value.MaxFileSizeMb} МБ.");

        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (!AllowedExtensions.Contains(ext))
            return FileCheckResult.Fail($"Формат {ext} не поддерживается. Разрешены: {string.Join(", ", AllowedExtensions)}.");

        if (ext == ".pdf")
        {
            var header = new byte[PdfSignature.Length];
            var read = await content.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct);
            content.Position = 0;
            if (read < header.Length || !header.AsSpan().SequenceEqual(PdfSignature))
                return FileCheckResult.Fail("Файл имеет расширение .pdf, но не является PDF-документом.");
        }

        var clean = await antivirus.IsCleanAsync(content, ct);
        content.Position = 0;
        if (!clean)
            return FileCheckResult.Fail("Антивирусная проверка не пройдена.");

        return FileCheckResult.Ok;
    }
}
