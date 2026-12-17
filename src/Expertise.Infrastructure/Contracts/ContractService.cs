using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Expertise.Domain.Common;
using Expertise.Domain.Contracts;
using Expertise.Domain.Projects;
using Expertise.Infrastructure.Eds;
using Expertise.Infrastructure.Files;
using Expertise.Infrastructure.Identity;
using Expertise.Infrastructure.Notifications;
using Expertise.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Expertise.Infrastructure.Contracts;

/// <summary>Условия договора и реквизиты сторон из формы.</summary>
public record ContractInput(
    decimal Amount, bool VatIncluded, int PrepaymentPercent, int PaymentDays, int TermWorkingDays,
    string CityRu, string CityKk, ContractParty Executor, ContractParty Customer);

public record ContractSignatureCheck(ContractSignature Signature, bool Valid, string? Error);

public record ContractVerification(bool FileIntact, IReadOnlyList<ContractSignatureCheck> Signatures)
{
    public bool IsValid => FileIntact && Signatures.Count > 0 && Signatures.All(s => s.Valid);
}

/// <summary>
/// Договор на проведение экспертизы: составление (с автозаполнением), формирование PDF,
/// подписание ЭЦП сторонами, возврат на доработку, проверка подписей и выгрузка пакета.
/// Доступ к данным ограничивают фильтры изоляции; права на действия проверяются здесь.
/// </summary>
public class ContractService(
    AppDbContext db,
    IFileStorage storage,
    EdsDocumentVerifier verifier,
    ICurrentUser currentUser,
    Notifier notify,
    TimeProvider clock)
{
    private static readonly TimeSpan Astana = TimeSpan.FromHours(5);
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private DateOnly Today => DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(Astana).DateTime);

    public static string Link(Guid projectId) => $"/Contracts/Project/{projectId}";

    // ================= Права =================

    public bool IsExecutorManager(Contract c) => IsExecutorManager(c.ExpertOrganizationId);
    public bool IsExecutorManager(Guid expertOrgId) =>
        currentUser.OrganizationId == expertOrgId && (currentUser.IsInRole(Roles.OrgAdmin) || currentUser.IsInRole(Roles.GroupLead));

    public bool IsCustomer(Contract c) =>
        currentUser.OrganizationId == c.CustomerOrganizationId && currentUser.IsInRole(Roles.Customer);

    /// <summary>За какую сторону пользователь может подписать (null — ни за какую).</summary>
    public ContractPartyRole? SigningParty(Contract c)
    {
        if (currentUser.OrganizationId == c.ExpertOrganizationId && (currentUser.IsInRole(Roles.OrgAdmin) || currentUser.IsInRole(Roles.Signer)))
            return ContractPartyRole.Executor;
        if (IsCustomer(c))
            return ContractPartyRole.Customer;
        return null;
    }

    public bool CanSign(Contract c) =>
        c.Status == ContractStatus.OnSigning && SigningParty(c) is { } party && c.Signatures.All(s => s.Party != party);

    public bool CanReturn(Contract c) => c.Status == ContractStatus.OnSigning && (IsExecutorManager(c) || IsCustomer(c));

    // ================= Чтение =================

    public async Task<(Project? Project, Contract? Contract)> ForProjectAsync(Guid projectId, CancellationToken ct = default)
    {
        var project = await db.Projects.Include(p => p.CustomerOrganization).Include(p => p.ExpertOrganization)
            .FirstOrDefaultAsync(p => p.Id == projectId, ct);
        if (project is null)
            return (null, null);
        var contract = await db.Contracts.Include(c => c.Signatures).FirstOrDefaultAsync(c => c.ProjectId == projectId, ct);
        return (project, contract);
    }

    public async Task<(Project Project, Contract Contract)?> FindAsync(Guid contractId, CancellationToken ct = default)
    {
        var contract = await db.Contracts.Include(c => c.Signatures).FirstOrDefaultAsync(c => c.Id == contractId, ct);
        if (contract is null)
            return null;
        var project = await db.Projects.FirstAsync(p => p.Id == contract.ProjectId, ct);
        return (project, contract);
    }

    // ================= Составление =================

    /// <summary>
    /// Новый договор. Реквизиты заполняются автоматически: наименования и БИН — из реестра организаций,
    /// казахские наименования — по организационно-правовой форме, остальное — из последнего договора
    /// с этой же организацией (если он был).
    /// </summary>
    public async Task<Contract> CreateAsync(Project project, CancellationToken ct = default)
    {
        if (!IsExecutorManager(project.ExpertOrganizationId))
            throw new DomainException("Договор составляет администратор или руководитель группы экспертной организации.");
        if (project.Status == ProjectStatus.Draft)
            throw new DomainException("Проект ещё не подан на экспертизу — договор составлять рано.");
        if (await db.Contracts.AnyAsync(c => c.ProjectId == project.Id, ct))
            throw new DomainException("Договор по этому проекту уже есть.");

        var contract = new Contract(project, currentUser.UserId!.Value, Now);
        var orgs = await db.Organizations
            .Where(o => o.Id == project.ExpertOrganizationId || o.Id == project.CustomerOrganizationId)
            .ToDictionaryAsync(o => o.Id, ct);

        var lastOwn = await db.Contracts.Where(c => c.ExpertOrganizationId == project.ExpertOrganizationId)
            .OrderByDescending(c => c.CreatedAt).FirstOrDefaultAsync(ct);
        var lastWithCustomer = await db.Contracts
            .Where(c => c.ExpertOrganizationId == project.ExpertOrganizationId && c.CustomerOrganizationId == project.CustomerOrganizationId)
            .OrderByDescending(c => c.CreatedAt).FirstOrDefaultAsync(ct);

        var executor = lastOwn?.Executor.Clone() ?? new ContractParty();
        Prefill(executor, orgs[project.ExpertOrganizationId].Name, orgs[project.ExpertOrganizationId].Bin);
        var customer = lastWithCustomer?.Customer.Clone() ?? new ContractParty();
        Prefill(customer, orgs[project.CustomerOrganizationId].Name, orgs[project.CustomerOrganizationId].Bin);

        contract.SetParty(ContractPartyRole.Executor, executor);
        contract.SetParty(ContractPartyRole.Customer, customer);
        if (lastOwn is not null)
        {
            contract.CityRu = lastOwn.CityRu;
            contract.CityKk = lastOwn.CityKk;
            contract.VatIncluded = lastOwn.VatIncluded;
            contract.PrepaymentPercent = lastOwn.PrepaymentPercent;
            contract.PaymentDays = lastOwn.PaymentDays;
            contract.TermWorkingDays = lastOwn.TermWorkingDays;
        }
        db.Contracts.Add(contract);
        return contract;
    }

    private static void Prefill(ContractParty party, string name, string bin)
    {
        party.NameRu = name;
        party.NameKk = KazakhHints.OrganizationName(name);
        party.Bin = bin;
        if (party.AddressKk == "" && party.AddressRu != "")
            party.AddressKk = KazakhHints.Address(party.AddressRu);
    }

    /// <summary>
    /// Сохранить черновик. Экспертная организация правит всё; заказчик — только свои реквизиты.
    /// Пустые казахские поля дополняются подсказками из русских.
    /// </summary>
    public void Save(Contract c, ContractInput input)
    {
        c.EnsureEditable();
        var executorSide = IsExecutorManager(c);
        if (!executorSide && !IsCustomer(c))
            throw new DomainException("Изменять договор могут экспертная организация и заказчик.");

        var customer = Completed(input.Customer);
        customer.Bin = c.Customer.Bin; // БИН стороны берётся из реестра и не редактируется
        c.SetParty(ContractPartyRole.Customer, customer);
        if (!executorSide)
            return;

        var executor = Completed(input.Executor);
        executor.Bin = c.Executor.Bin;
        c.SetParty(ContractPartyRole.Executor, executor);
        c.SetTerms(input.Amount, input.VatIncluded, input.PrepaymentPercent, input.PaymentDays, input.TermWorkingDays,
            input.CityRu, string.IsNullOrWhiteSpace(input.CityKk) ? KazakhHints.City(input.CityRu) : input.CityKk);
    }

    private static ContractParty Completed(ContractParty p)
    {
        var x = p.Clone();
        if (string.IsNullOrWhiteSpace(x.NameKk) && !string.IsNullOrWhiteSpace(x.NameRu)) x.NameKk = KazakhHints.OrganizationName(x.NameRu);
        if (string.IsNullOrWhiteSpace(x.AddressKk) && !string.IsNullOrWhiteSpace(x.AddressRu)) x.AddressKk = KazakhHints.Address(x.AddressRu);
        if (string.IsNullOrWhiteSpace(x.HeadPositionKk) && !string.IsNullOrWhiteSpace(x.HeadPositionRu)) x.HeadPositionKk = KazakhHints.Position(x.HeadPositionRu);
        return x;
    }

    /// <summary>Предпросмотр черновика (на лету, нигде не сохраняется).</summary>
    public static byte[] Preview(Contract c, Project p) => ContractPdf.Render(c, p);

    /// <summary>Сформировать окончательную редакцию: дата, PDF в хранилище, SHA-256. Дальше — только подписи.</summary>
    public async Task FreezeAsync(Contract c, Project p, CancellationToken ct = default)
    {
        if (!IsExecutorManager(c))
            throw new DomainException("Направить договор на подписание может экспертная организация.");
        c.Freeze(Today);
        var pdf = ContractPdf.Render(c, p);
        var stored = await storage.SaveAsync(new MemoryStream(pdf), ct);
        c.AttachFile(stored.Sha256, stored.StoragePath, stored.SizeBytes);

        var title = $"Договор {c.Number} направлен на подписание";
        await notify.ToRolesAsync(c.CustomerOrganizationId, [Roles.Customer], title,
            "Проверьте текст и подпишите договор ЭЦП.", Link(p.Id), ct);
        await notify.ToRolesAsync(c.ExpertOrganizationId, [Roles.Signer, Roles.OrgAdmin], title,
            "Подпишите договор ЭЦП со стороны исполнителя.", Link(p.Id), ct);
    }

    public async Task ReturnAsync(Contract c, string? reason, CancellationToken ct = default)
    {
        if (!CanReturn(c))
            throw new DomainException("Вернуть договор на доработку нельзя.");
        var fromCustomer = IsCustomer(c);
        c.ReturnToDraft(reason);
        var title = $"Договор {c.Number} возвращён на доработку";
        if (fromCustomer)
            await notify.ToRolesAsync(c.ExpertOrganizationId, [Roles.OrgAdmin, Roles.GroupLead], title, reason, Link(c.ProjectId), ct);
        else
            await notify.ToRolesAsync(c.CustomerOrganizationId, [Roles.Customer], title, reason, Link(c.ProjectId), ct);
    }

    // ================= Подписание =================

    /// <summary>Байты окончательной редакции — для подписи в NCALayer.</summary>
    public async Task<byte[]> FileAsync(Contract c, CancellationToken ct = default)
    {
        if (c.FileStoragePath is null)
            throw new DomainException("Договор ещё не сформирован.");
        await using var s = storage.OpenRead(c.FileStoragePath);
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms, ct);
        return ms.ToArray();
    }

    /// <summary>
    /// Принять ЭЦП стороны. Подпись проверяется над байтами файла из хранилища; сертификат должен быть
    /// ключом ПОДПИСИ юридического лица с БИН этой стороны; если к учётной записи привязан ключ — ИИН совпадает.
    /// </summary>
    public async Task<(ContractSignature Signature, bool Completed)> SignAsync(Contract c, string? cmsBase64, string? sha256,
        CancellationToken ct = default)
    {
        var party = SigningParty(c) ?? throw new DomainException(
            "Подписать договор может подписант или администратор экспертной организации либо заказчик.");
        if (c.Status != ContractStatus.OnSigning)
            throw new DomainException("Договор не на подписании.");
        if (sha256 != c.FileSha256)
            throw new DomainException("Пока вы подписывали, договор изменился. Обновите страницу и подпишите заново.");

        var data = await FileAsync(c, ct);
        if (Convert.ToHexStringLower(SHA256.HashData(data)) != c.FileSha256)
            throw new DomainException("Файл договора в хранилище повреждён — подписание невозможно. Обратитесь в поддержку.");

        var check = await verifier.VerifyDetachedAsync(cmsBase64, data, ct: ct);
        if (!check.Ok)
            throw new DomainException(check.Error!);
        var signer = check.Signer!;

        var orgId = c.OrganizationOf(party);
        var orgBin = await db.Organizations.Where(o => o.Id == orgId).Select(o => o.Bin).FirstAsync(ct);
        if (signer.Identity.Bin is null)
            throw new DomainException("Это ключ физического лица. Договор подписывается ключом сотрудника организации (с БИН).");
        if (signer.Identity.Bin != orgBin)
            throw new DomainException($"Ключ выдан другой организации (БИН {signer.Identity.Bin}). Нужен ключ с БИН {orgBin}.");

        var user = await db.Users.FirstAsync(u => u.Id == currentUser.UserId, ct);
        if (user.Iin is not null && user.Iin != signer.Identity.Iin)
            throw new DomainException("Ключ принадлежит другому человеку: ИИН в сертификате не совпадает с привязанным к вашей учётной записи.");

        var signature = new ContractSignature
        {
            Party = party,
            SignerUserId = user.Id,
            SignerName = signer.Identity.FullName,
            SignerIin = signer.Identity.Iin,
            OrganizationName = signer.Identity.OrganizationName,
            OrganizationBin = signer.Identity.Bin,
            CertificateSerial = signer.CertificateSerial,
            CertificateIssuer = signer.CertificateIssuer,
            CertificateNotBefore = signer.NotBefore,
            CertificateNotAfter = signer.NotAfter,
            KeyAlgorithm = signer.KeyAlgorithm,
            SignedSha256 = c.FileSha256!,
            CmsBase64 = cmsBase64!.Trim(),
            SignedAt = Now
        };
        var completed = c.AddSignature(signature, Now);
        db.ContractSignatures.Add(signature);

        var link = Link(c.ProjectId);
        if (completed)
        {
            await notify.ToRolesAsync(c.CustomerOrganizationId, [Roles.Customer], $"Договор {c.Number} подписан обеими сторонами", null, link, ct);
            await notify.ToRolesAsync(c.ExpertOrganizationId, [Roles.OrgAdmin, Roles.GroupLead, Roles.Signer],
                $"Договор {c.Number} подписан обеими сторонами", null, link, ct);
        }
        else if (party == ContractPartyRole.Executor)
            await notify.ToRolesAsync(c.CustomerOrganizationId, [Roles.Customer],
                $"Исполнитель подписал договор {c.Number} — нужна ваша подпись", null, link, ct);
        else
            await notify.ToRolesAsync(c.ExpertOrganizationId, [Roles.Signer, Roles.OrgAdmin],
                $"Заказчик подписал договор {c.Number} — нужна подпись исполнителя", null, link, ct);
        return (signature, completed);
    }

    /// <summary>Повторная проверка: файл не изменён, каждая подпись верна на момент подписания.</summary>
    public async Task<ContractVerification> VerifyAsync(Contract c, CancellationToken ct = default)
    {
        if (c.FileStoragePath is null)
            return new ContractVerification(false, []);
        var data = await FileAsync(c, ct);
        var intact = Convert.ToHexStringLower(SHA256.HashData(data)) == c.FileSha256;
        var results = new List<ContractSignatureCheck>();
        foreach (var s in c.Signatures.OrderBy(s => s.SignedAt))
        {
            var r = await verifier.VerifyDetachedAsync(s.CmsBase64, data, s.SignedAt, ct);
            var sameSigner = r.Ok && r.Signer!.Identity.Iin == s.SignerIin;
            results.Add(new ContractSignatureCheck(s, r.Ok && sameSigner && s.SignedSha256 == c.FileSha256,
                r.Error ?? (sameSigner ? null : "Сертификат в подписи не совпадает с сохранёнными данными.")));
        }
        return new ContractVerification(intact, results);
    }

    // ================= Выгрузка =================

    public static string SignatureFileName(Contract c, ContractSignature s) =>
        $"{c.Number.Replace('/', '-')}-{(s.Party == ContractPartyRole.Executor ? "Орындаушы-Исполнитель" : "Тапсырыс-беруші-Заказчик")}.cms";

    /// <summary>
    /// ZIP-пакет: подлинник PDF, файлы подписей CMS, PDF с листом сведений об ЭЦП и инструкция по проверке.
    /// </summary>
    public async Task<byte[]> PackageAsync(Contract c, Project p, CancellationToken ct = default)
    {
        var original = await FileAsync(c, ct);
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, byte[] bytes)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                entry.LastWriteTime = c.SignedAt ?? c.CreatedAt;
                using var s = entry.Open();
                s.Write(bytes);
            }

            Add(ContractPdf.FileName(c), original);
            foreach (var s in c.Signatures.OrderBy(s => s.SignedAt))
                Add(SignatureFileName(c, s), Convert.FromBase64String(s.CmsBase64));
            Add("Лист-подписей-Қолтаңбалар.pdf", ContractPdf.Render(c, p, c.Signatures));
            Add("README.txt", Encoding.UTF8.GetBytes(Readme(c)));
        }
        return ms.ToArray();
    }

    private static string Readme(Contract c)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Шарт / Договор № {c.Number}");
        sb.AppendLine($"Статус: {(c.Status == ContractStatus.Signed ? "подписан обеими сторонами" : "на подписании")}");
        sb.AppendLine();
        sb.AppendLine($"Подлинник: {ContractPdf.FileName(c)}");
        sb.AppendLine($"SHA-256:   {c.FileSha256}");
        sb.AppendLine();
        sb.AppendLine("Подписи (CMS/PKCS#7, открепленные, формат NCALayer):");
        foreach (var s in c.Signatures.OrderBy(s => s.SignedAt))
            sb.AppendLine($"  {SignatureFileName(c, s)} — {s.SignerName}, ИИН {s.SignerIin}, БИН {s.OrganizationBin}, " +
                          $"сертификат {s.CertificateSerial}, {new DateTimeOffset(s.SignedAt, TimeSpan.Zero).ToOffset(Astana):dd.MM.yyyy HH:mm} (UTC+5)");
        sb.AppendLine();
        sb.AppendLine("Как проверить вне системы:");
        sb.AppendLine("  • ezSigner / сервис проверки ЭЦП на ezsigner.kz: загрузить PDF и файл .cms;");
        sb.AppendLine("  • OpenSSL (только RSA):");
        sb.AppendLine($"    openssl cms -verify -binary -inform DER -in <подпись>.cms -content \"{ContractPdf.FileName(c)}\" -noverify -out /dev/null");
        sb.AppendLine("    (-noverify пропускает цепочку; чтобы проверить её, укажите -CAfile с корневыми сертификатами НУЦ РК).");
        sb.AppendLine();
        sb.AppendLine("Лист подписей — для сведения; юридическую силу имеют подлинник PDF и файлы .cms.");
        return sb.ToString();
    }
}
