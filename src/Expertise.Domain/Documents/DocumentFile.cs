using Expertise.Domain.Common;
using Expertise.Domain.Projects;

namespace Expertise.Domain.Documents;

/// <summary>
/// Логический документ проекта (например, «Раздел АР»). Сам файл никогда не перезаписывается:
/// каждая загрузка создаёт новую <see cref="FileVersion"/> со своей контрольной суммой (п. 6 ТЗ).
/// </summary>
public class DocumentFile : IOrganizationScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ProjectId { get; set; }
    public Project? Project { get; set; }

    public required string Title { get; set; }

    public Guid ExpertOrganizationId { get; set; }
    public Guid CustomerOrganizationId { get; set; }

    public List<FileVersion> Versions { get; private set; } = [];

    public FileVersion? CurrentVersion => Versions.MaxBy(v => v.VersionNumber);

    public static DocumentFile CreateFor(Project project, string title) => new()
    {
        ProjectId = project.Id,
        Project = project,
        Title = title,
        ExpertOrganizationId = project.ExpertOrganizationId,
        CustomerOrganizationId = project.CustomerOrganizationId
    };

    public FileVersion AddVersion(string originalFileName, string contentType, long sizeBytes,
        string sha256, string storagePath, Guid uploadedByUserId, DateTime now)
    {
        var version = new FileVersion
        {
            DocumentFileId = Id,
            VersionNumber = (Versions.Count == 0 ? 0 : Versions.Max(v => v.VersionNumber)) + 1,
            OriginalFileName = originalFileName,
            ContentType = contentType,
            SizeBytes = sizeBytes,
            Sha256 = sha256,
            StoragePath = storagePath,
            UploadedByUserId = uploadedByUserId,
            UploadedAt = now
        };
        Versions.Add(version);
        return version;
    }
}

/// <summary>Неизменяемая версия файла: автор, дата, размер, формат и SHA-256.</summary>
public class FileVersion
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid DocumentFileId { get; set; }
    public DocumentFile? DocumentFile { get; set; }

    public int VersionNumber { get; set; }
    public required string OriginalFileName { get; set; }
    public required string ContentType { get; set; }
    public long SizeBytes { get; set; }
    public required string Sha256 { get; set; }
    public required string StoragePath { get; set; }
    public Guid UploadedByUserId { get; set; }
    public DateTime UploadedAt { get; set; }
}
