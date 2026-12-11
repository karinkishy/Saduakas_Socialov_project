using Expertise.Domain.Audit;
using Expertise.Domain.Cases;
using Expertise.Domain.Common;
using Expertise.Domain.Conclusions;
using Expertise.Domain.Documents;
using Expertise.Domain.Integration;
using Expertise.Domain.Notifications;
using Expertise.Domain.Organizations;
using Expertise.Domain.Projects;
using Expertise.Domain.Remarks;
using Expertise.Infrastructure.Identity;
using Expertise.Infrastructure.Signing;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Expertise.Infrastructure.Persistence;

public class AppDbContext(DbContextOptions<AppDbContext> options, ICurrentUser currentUser)
    : IdentityDbContext<AppUser, AppRole, Guid>(options)
{
    /// <summary>
    /// Организация текущего пользователя. На это свойство ссылаются глобальные фильтры:
    /// EF Core подставляет его значение заново при каждом запросе.
    /// Если пользователь не вошёл в систему, значение null — и фильтры не вернут ничего.
    /// </summary>
    private Guid? CurrentOrganizationId => currentUser.OrganizationId;

    /// <summary>Текущий пользователь — для фильтра уведомлений: каждый видит только свои.</summary>
    private Guid? CurrentUserId => currentUser.UserId;

    public DbSet<Organization> Organizations => Set<Organization>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<DocumentFile> DocumentFiles => Set<DocumentFile>();
    public DbSet<FileVersion> FileVersions => Set<FileVersion>();
    public DbSet<ExpertCase> ExpertCases => Set<ExpertCase>();
    public DbSet<CaseSection> CaseSections => Set<CaseSection>();
    public DbSet<SectionAssignment> SectionAssignments => Set<SectionAssignment>();
    public DbSet<ConflictOfInterestRule> ConflictOfInterestRules => Set<ConflictOfInterestRule>();
    public DbSet<Remark> Remarks => Set<Remark>();
    public DbSet<RemarkMessage> RemarkMessages => Set<RemarkMessage>();
    public DbSet<Conclusion> Conclusions => Set<Conclusion>();
    public DbSet<Signature> Signatures => Set<Signature>();
    public DbSet<PortalMessage> PortalMessages => Set<PortalMessage>();
    public DbSet<PortalAttempt> PortalAttempts => Set<PortalAttempt>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<UserSigningKey> UserSigningKeys => Set<UserSigningKey>();

    protected override void ConfigureConventions(ModelConfigurationBuilder builder)
    {
        // Все enum храним строками — в БД видно «Submitted», а не «1».
        builder.Properties<Enum>().HaveConversion<string>().HaveMaxLength(40);
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);

        b.Entity<AppUser>(e =>
        {
            e.Property(u => u.FullName).HasMaxLength(200);
            e.Property(u => u.Iin).HasMaxLength(12);
            // В одной организации один ИИН — одна учётная запись (по ним идёт вход по ЭЦП).
            e.HasIndex(u => new { u.OrganizationId, u.Iin }).IsUnique().HasFilter("\"Iin\" IS NOT NULL");
            e.HasOne(u => u.Organization).WithMany().HasForeignKey(u => u.OrganizationId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<Organization>(e =>
        {
            e.Property(o => o.Name).HasMaxLength(300);
            e.Property(o => o.Bin).HasMaxLength(12);
            e.HasIndex(o => o.Bin).IsUnique();
        });

        b.Entity<Project>(e =>
        {
            e.Property(p => p.RegistrationNumber).HasMaxLength(30);
            e.HasIndex(p => p.RegistrationNumber).IsUnique();
            e.Property(p => p.Name).HasMaxLength(500);
            e.Property(p => p.ObjectAddress).HasMaxLength(500);
            e.Property(p => p.DesignerName).HasMaxLength(300);
            e.HasOne(p => p.CustomerOrganization).WithMany().HasForeignKey(p => p.CustomerOrganizationId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne(p => p.ExpertOrganization).WithMany().HasForeignKey(p => p.ExpertOrganizationId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasMany(p => p.Documents).WithOne(d => d.Project).HasForeignKey(d => d.ProjectId);
            e.HasOne(p => p.Case).WithOne(c => c.Project).HasForeignKey<ExpertCase>(c => c.ProjectId);
        });

        b.Entity<DocumentFile>(e =>
        {
            e.Property(d => d.Title).HasMaxLength(300);
            e.HasMany(d => d.Versions).WithOne(v => v.DocumentFile).HasForeignKey(v => v.DocumentFileId);
        });

        b.Entity<FileVersion>(e =>
        {
            e.HasIndex(v => new { v.DocumentFileId, v.VersionNumber }).IsUnique();
            e.Property(v => v.Sha256).HasMaxLength(64).IsFixedLength();
            e.Property(v => v.OriginalFileName).HasMaxLength(300);
            e.Property(v => v.ContentType).HasMaxLength(150);
            e.Property(v => v.StoragePath).HasMaxLength(300);
        });

        b.Entity<ExpertCase>(e =>
        {
            e.HasMany(c => c.Sections).WithOne(s => s.ExpertCase).HasForeignKey(s => s.ExpertCaseId);
            e.HasMany(c => c.Remarks).WithOne(r => r.ExpertCase).HasForeignKey(r => r.ExpertCaseId);
            e.HasMany(c => c.Conclusions).WithOne(c => c.ExpertCase).HasForeignKey(c => c.ExpertCaseId);
        });

        b.Entity<CaseSection>(e =>
        {
            e.Property(s => s.Code).HasMaxLength(10);
            e.Property(s => s.Name).HasMaxLength(200);
            e.HasMany(s => s.Assignments).WithOne(a => a.Section).HasForeignKey(a => a.CaseSectionId);
        });

        b.Entity<SectionAssignment>().Property(a => a.Reason).HasMaxLength(500);
        b.Entity<ConflictOfInterestRule>().Property(r => r.Reason).HasMaxLength(500);

        b.Entity<Remark>(e =>
        {
            e.HasOne(r => r.Section).WithMany().HasForeignKey(r => r.CaseSectionId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne(r => r.FileVersion).WithMany().HasForeignKey(r => r.FileVersionId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasMany(r => r.Messages).WithOne(m => m.Remark).HasForeignKey(m => m.RemarkId);
            e.Property(r => r.PageRef).HasMaxLength(100);
            e.Property(r => r.NormativeReference).HasMaxLength(500);
        });

        b.Entity<Conclusion>(e =>
        {
            e.HasIndex(c => new { c.ExpertCaseId, c.VersionNumber }).IsUnique();
            e.Property(c => c.ContentSha256).HasMaxLength(64).IsFixedLength();
            e.HasMany(c => c.Signatures).WithOne(s => s.Conclusion).HasForeignKey(s => s.ConclusionId);
        });

        b.Entity<Signature>(e =>
        {
            e.HasIndex(s => new { s.ConclusionId, s.SignerUserId }).IsUnique();
            e.Property(s => s.SignerName).HasMaxLength(200);
            e.Property(s => s.SignerRole).HasMaxLength(40);
            e.Property(s => s.SignedSha256).HasMaxLength(64).IsFixedLength();
            e.Property(s => s.KeyThumbprint).HasMaxLength(64);
        });

        b.Entity<UserSigningKey>(e =>
        {
            e.HasIndex(k => k.UserId);
            e.Property(k => k.Thumbprint).HasMaxLength(64);
            e.Property(k => k.Id).ValueGeneratedNever();
        });

        b.Entity<PortalMessage>(e =>
        {
            e.HasIndex(m => m.CorrelationId).IsUnique();
            e.HasIndex(m => new { m.Status, m.NextAttemptAt });
            e.Property(m => m.MessageType).HasMaxLength(100);
            e.Property(m => m.PayloadJson).HasColumnType("jsonb");
            e.HasIndex(m => m.ExpertCaseId);
            e.HasMany(m => m.AttemptLog).WithOne(a => a.Message).HasForeignKey(a => a.PortalMessageId);
        });

        b.Entity<PortalAttempt>(e =>
        {
            e.Property(a => a.Receipt).HasMaxLength(100);
            e.Property(a => a.Error).HasMaxLength(1000);
        });

        b.Entity<Notification>(e =>
        {
            e.Property(n => n.Title).HasMaxLength(300);
            e.Property(n => n.Text).HasMaxLength(2000);
            e.Property(n => n.Link).HasMaxLength(500);
            e.Property(n => n.DedupKey).HasMaxLength(200);
            e.HasIndex(n => new { n.UserId, n.ReadAt });
            e.HasIndex(n => new { n.UserId, n.DedupKey }).IsUnique().HasFilter("\"DedupKey\" IS NOT NULL");
        });

        b.Entity<AuditEvent>(e =>
        {
            e.Property(a => a.Action).HasMaxLength(100);
            e.Property(a => a.EntityType).HasMaxLength(100);
            e.Property(a => a.EntityId).HasMaxLength(100);
            e.Property(a => a.UserName).HasMaxLength(200);
            e.Property(a => a.PrevHash).HasMaxLength(64).IsFixedLength();
            e.Property(a => a.Hash).HasMaxLength(64).IsFixedLength();
            e.HasIndex(a => a.OrganizationId);
        });

        ConfigureTenantIsolation(b);

        // Guid-ключи доменных сущностей генерируются в коде (Guid.CreateVersion7()).
        // Говорим EF, что БД их не генерирует, иначе новая сущность с уже заполненным Id,
        // добавленная через навигацию (project.Accept() → Case), считалась бы существующей.
        foreach (var entity in b.Model.GetEntityTypes()
                     .Where(t => t.ClrType.Namespace?.StartsWith("Expertise.Domain") == true))
        {
            var key = entity.FindPrimaryKey();
            if (key is { Properties.Count: 1 } && key.Properties[0].ClrType == typeof(Guid))
                key.Properties[0].ValueGenerated = Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never;
        }
    }

    /// <summary>
    /// Изоляция данных организаций (п. 2, 8, 11 ТЗ). Фильтры применяются ко всем запросам
    /// автоматически, поэтому забыть «where OrganizationId = ...» в контроллере невозможно.
    /// Обойти фильтр можно только явно, через IgnoreQueryFilters().
    /// </summary>
    private void ConfigureTenantIsolation(ModelBuilder b)
    {
        ScopeToOrganization<Project>(b);
        ScopeToOrganization<DocumentFile>(b);
        ScopeToOrganization<ExpertCase>(b);
        ScopeToOrganization<Remark>(b);
        ScopeToOrganization<Conclusion>(b);
        ScopeToOrganization<PortalMessage>(b);

        // Дочерние сущности фильтруются через родителя.
        b.Entity<FileVersion>().HasQueryFilter(v =>
            v.DocumentFile!.ExpertOrganizationId == CurrentOrganizationId ||
            v.DocumentFile!.CustomerOrganizationId == CurrentOrganizationId);
        b.Entity<CaseSection>().HasQueryFilter(s =>
            s.ExpertCase!.ExpertOrganizationId == CurrentOrganizationId ||
            s.ExpertCase!.CustomerOrganizationId == CurrentOrganizationId);
        b.Entity<SectionAssignment>().HasQueryFilter(a =>
            a.Section!.ExpertCase!.ExpertOrganizationId == CurrentOrganizationId);
        b.Entity<RemarkMessage>().HasQueryFilter(m =>
            m.Remark!.ExpertOrganizationId == CurrentOrganizationId ||
            m.Remark!.CustomerOrganizationId == CurrentOrganizationId);
        b.Entity<PortalAttempt>().HasQueryFilter(a =>
            a.Message!.ExpertOrganizationId == CurrentOrganizationId ||
            a.Message!.CustomerOrganizationId == CurrentOrganizationId);
        b.Entity<Signature>().HasQueryFilter(s =>
            s.Conclusion!.ExpertOrganizationId == CurrentOrganizationId ||
            s.Conclusion!.CustomerOrganizationId == CurrentOrganizationId);

        b.Entity<AuditEvent>().HasQueryFilter(a => a.OrganizationId == CurrentOrganizationId);
        b.Entity<Notification>().HasQueryFilter(n => n.UserId == CurrentUserId);
    }

    private void ScopeToOrganization<T>(ModelBuilder b) where T : class, IOrganizationScoped =>
        b.Entity<T>().HasQueryFilter(e =>
            e.ExpertOrganizationId == CurrentOrganizationId ||
            e.CustomerOrganizationId == CurrentOrganizationId);
}
