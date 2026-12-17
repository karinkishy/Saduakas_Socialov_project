using System.ComponentModel.DataAnnotations;
using Expertise.Domain.Common;
using Expertise.Domain.Projects;

namespace Expertise.Domain.Contracts;

public enum ContractStatus
{
    [Display(Name = "Черновик")] Draft,
    [Display(Name = "На подписании")] OnSigning,
    [Display(Name = "Подписан")] Signed
}

public enum ContractPartyRole
{
    [Display(Name = "Исполнитель")] Executor,
    [Display(Name = "Заказчик")] Customer
}

public enum SignatoryBasis
{
    [Display(Name = "Устав")] Charter,
    [Display(Name = "Доверенность")] PowerOfAttorney
}

/// <summary>
/// Реквизиты стороны договора на двух языках. Сохраняются в договоре как снимок:
/// изменение данных организации потом не меняет уже составленный договор.
/// </summary>
public class ContractParty
{
    public string NameRu { get; set; } = "";
    public string NameKk { get; set; } = "";
    public string Bin { get; set; } = "";
    public string AddressRu { get; set; } = "";
    public string AddressKk { get; set; } = "";

    /// <summary>Должность подписанта: «Директор» / «Директор».</summary>
    public string HeadPositionRu { get; set; } = "Директор";
    public string HeadPositionKk { get; set; } = "Директор";
    public string HeadName { get; set; } = "";

    /// <summary>«в лице …» в родительном падеже. Пусто — строится автоматически.</summary>
    public string? RepresentedByRu { get; set; }

    public SignatoryBasis Basis { get; set; } = SignatoryBasis.Charter;
    public string? PowerOfAttorneyNumber { get; set; }
    public DateOnly? PowerOfAttorneyDate { get; set; }

    public string Iik { get; set; } = "";
    public string Bik { get; set; } = "";
    public string BankName { get; set; } = "";
    public string? Phone { get; set; }
    public string? Email { get; set; }

    public ContractParty Clone() => (ContractParty)MemberwiseClone();

    /// <summary>Чего не хватает, чтобы договор можно было сформировать.</summary>
    public IEnumerable<string> Problems(string who)
    {
        if (string.IsNullOrWhiteSpace(NameRu) || string.IsNullOrWhiteSpace(NameKk))
            yield return $"{who}: наименование на казахском и русском языках";
        if (!(Bin.Length == 12 && Bin.All(char.IsAsciiDigit)))
            yield return $"{who}: БИН (12 цифр)";
        if (string.IsNullOrWhiteSpace(AddressRu) || string.IsNullOrWhiteSpace(AddressKk))
            yield return $"{who}: юридический адрес на двух языках";
        if (string.IsNullOrWhiteSpace(HeadName) || HeadName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).Length < 2)
            yield return $"{who}: ФИО подписанта (фамилия и имя)";
        if (string.IsNullOrWhiteSpace(HeadPositionRu) || string.IsNullOrWhiteSpace(HeadPositionKk))
            yield return $"{who}: должность подписанта на двух языках";
        if (Basis == SignatoryBasis.PowerOfAttorney && (string.IsNullOrWhiteSpace(PowerOfAttorneyNumber) || PowerOfAttorneyDate is null))
            yield return $"{who}: номер и дата доверенности";
        if (!IsValidIik(Iik))
            yield return $"{who}: ИИК (20 символов, начинается с KZ)";
        if (!(Bik.Trim().Length == 8 && Bik.Trim().All(char.IsAsciiLetterOrDigit)))
            yield return $"{who}: БИК банка (8 символов)";
        if (string.IsNullOrWhiteSpace(BankName))
            yield return $"{who}: наименование банка";
    }

    public static bool IsValidIik(string? iik)
    {
        var v = (iik ?? "").Replace(" ", "").ToUpperInvariant();
        return v.Length == 20 && v.StartsWith("KZ") && v[2..].All(char.IsAsciiLetterOrDigit);
    }

    public void Normalize()
    {
        string[] optional = [nameof(RepresentedByRu), nameof(PowerOfAttorneyNumber), nameof(Phone), nameof(Email)];
        foreach (var p in typeof(ContractParty).GetProperties().Where(p => p.PropertyType == typeof(string) && p.CanWrite))
            p.SetValue(this, p.GetValue(this) is string s ? s.Trim() : optional.Contains(p.Name) ? null : "");
        Iik = Iik.Replace(" ", "").ToUpperInvariant();
        Bik = Bik.ToUpperInvariant();
        foreach (var name in optional)
            if (typeof(ContractParty).GetProperty(name)!.GetValue(this) is "")
                typeof(ContractParty).GetProperty(name)!.SetValue(this, null);
        if (Basis == SignatoryBasis.Charter)
        {
            PowerOfAttorneyNumber = null;
            PowerOfAttorneyDate = null;
        }
    }
}

/// <summary>
/// Договор на проведение комплексной вневедомственной экспертизы между заказчиком и экспертной
/// организацией. Текст формируется автоматически на казахском и русском языках.
///
/// Черновик → «На подписании»: PDF формируется один раз и «замораживается» (SHA-256), обе стороны
/// подписывают ЭЦП именно эти байты (CMS через NCALayer). Когда подписали обе — «Подписан».
/// Вернуть на доработку можно до последней подписи; поставленные подписи при этом аннулируются.
/// </summary>
public class Contract : IOrganizationScoped
{
    public const decimal VatRate = 0.12m;

    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ProjectId { get; private set; }
    public Project? Project { get; set; }

    public Guid ExpertOrganizationId { get; set; }
    public Guid CustomerOrganizationId { get; set; }

    public string Number { get; set; } = "";
    public ContractStatus Status { get; private set; } = ContractStatus.Draft;

    /// <summary>Редакция: растёт при каждом возврате на доработку.</summary>
    public int Version { get; private set; } = 1;

    public string CityRu { get; set; } = "Астана";
    public string CityKk { get; set; } = "Астана";

    /// <summary>Стоимость экспертизы, тенге.</summary>
    public decimal Amount { get; set; }
    public bool VatIncluded { get; set; } = true;
    public int PrepaymentPercent { get; set; } = 100;
    public int PaymentDays { get; set; } = 5;

    /// <summary>Срок проведения экспертизы, рабочих дней.</summary>
    public int TermWorkingDays { get; set; } = 45;

    public ContractParty Executor { get; set; } = new();
    public ContractParty Customer { get; set; } = new();

    public Guid CreatedByUserId { get; set; }
    public DateTime CreatedAt { get; set; }

    /// <summary>Дата договора — день формирования окончательной редакции.</summary>
    public DateOnly? ContractDate { get; private set; }

    public string? FileSha256 { get; private set; }
    public string? FileStoragePath { get; private set; }
    public long? FileSizeBytes { get; private set; }

    public DateTime? SignedAt { get; private set; }
    public string? LastReturnReason { get; private set; }

    public List<ContractSignature> Signatures { get; private set; } = [];

    public bool IsEditable => Status == ContractStatus.Draft;
    public decimal VatAmount => VatIncluded ? Math.Round(Amount * VatRate / (1 + VatRate), 2) : 0;

    private Contract() { } // для EF Core

    public Contract(Project project, Guid createdBy, DateTime now)
    {
        ProjectId = project.Id;
        ExpertOrganizationId = project.ExpertOrganizationId;
        CustomerOrganizationId = project.CustomerOrganizationId;
        Number = $"{project.RegistrationNumber}/Д";
        CreatedByUserId = createdBy;
        CreatedAt = now;
    }

    public ContractParty PartyOf(ContractPartyRole role) => role == ContractPartyRole.Executor ? Executor : Customer;
    public Guid OrganizationOf(ContractPartyRole role) => role == ContractPartyRole.Executor ? ExpertOrganizationId : CustomerOrganizationId;

    public void EnsureEditable()
    {
        if (!IsEditable)
            throw new DomainException("Договор уже на подписании или подписан. Чтобы изменить его, верните договор на доработку.");
    }

    public void SetTerms(decimal amount, bool vatIncluded, int prepaymentPercent, int paymentDays, int termWorkingDays,
        string cityRu, string cityKk)
    {
        EnsureEditable();
        if (amount <= 0 || amount > 100_000_000_000m)
            throw new DomainException("Укажите стоимость экспертизы больше нуля.");
        if (prepaymentPercent is < 0 or > 100)
            throw new DomainException("Предоплата — от 0 до 100 %.");
        if (paymentDays is < 1 or > 90)
            throw new DomainException("Срок оплаты — от 1 до 90 банковских дней.");
        if (termWorkingDays is < 1 or > 365)
            throw new DomainException("Срок экспертизы — от 1 до 365 рабочих дней.");
        Amount = Math.Round(amount, 2);
        VatIncluded = vatIncluded;
        PrepaymentPercent = prepaymentPercent;
        PaymentDays = paymentDays;
        TermWorkingDays = termWorkingDays;
        CityRu = string.IsNullOrWhiteSpace(cityRu) ? "Астана" : cityRu.Trim();
        CityKk = string.IsNullOrWhiteSpace(cityKk) ? CityRu : cityKk.Trim();
    }

    public void SetParty(ContractPartyRole role, ContractParty party)
    {
        EnsureEditable();
        var copy = party.Clone();
        copy.Normalize();
        if (role == ContractPartyRole.Executor) Executor = copy;
        else Customer = copy;
    }

    public IReadOnlyList<string> Problems()
    {
        var list = Executor.Problems("Исполнитель").Concat(Customer.Problems("Заказчик")).ToList();
        if (Amount <= 0)
            list.Add("Стоимость экспертизы");
        return list;
    }

    /// <summary>
    /// Окончательная редакция: фиксируется дата договора (она входит в текст), правка закрывается.
    /// Сразу после этого сервис формирует PDF и прикрепляет его через <see cref="AttachFile"/>.
    /// </summary>
    public void Freeze(DateOnly date)
    {
        EnsureEditable();
        var problems = Problems();
        if (problems.Count > 0)
            throw new DomainException("Заполните: " + string.Join("; ", problems) + ".");
        ContractDate = date;
        Status = ContractStatus.OnSigning;
        LastReturnReason = null;
    }

    /// <summary>PDF окончательной редакции — именно его байты подписывают обе стороны.</summary>
    public void AttachFile(string sha256, string storagePath, long size)
    {
        if (Status != ContractStatus.OnSigning || FileSha256 is not null)
            throw new DomainException("Файл договора уже сформирован.");
        FileSha256 = sha256;
        FileStoragePath = storagePath;
        FileSizeBytes = size;
    }

    /// <summary>Подпись стороны. Возвращает true, если подписали обе стороны.</summary>
    public bool AddSignature(ContractSignature signature, DateTime now)
    {
        if (Status != ContractStatus.OnSigning || FileSha256 is null)
            throw new DomainException(Status == ContractStatus.Signed
                ? "Договор уже подписан обеими сторонами."
                : "Договор ещё не сформирован для подписания.");
        if (signature.SignedSha256 != FileSha256)
            throw new DomainException("Подпись поставлена не под текущую редакцию договора. Обновите страницу.");
        if (Signatures.Any(s => s.Party == signature.Party))
            throw new DomainException($"{(signature.Party == ContractPartyRole.Executor ? "Исполнитель" : "Заказчик")} уже подписал договор.");

        signature.ContractId = Id;
        signature.ContractVersion = Version;
        Signatures.Add(signature);
        if (Signatures.Select(s => s.Party).Distinct().Count() == 2)
        {
            Status = ContractStatus.Signed;
            SignedAt = now;
            return true;
        }
        return false;
    }

    /// <summary>Вернуть на доработку. Подписи этой редакции аннулируются, номер редакции растёт.</summary>
    public void ReturnToDraft(string? reason)
    {
        if (Status != ContractStatus.OnSigning)
            throw new DomainException(Status == ContractStatus.Signed
                ? "Подписанный обеими сторонами договор изменить нельзя — оформите дополнительное соглашение."
                : "Договор уже в работе (черновик).");
        if (string.IsNullOrWhiteSpace(reason))
            throw new DomainException("Укажите, что нужно исправить.");
        Status = ContractStatus.Draft;
        Version++;
        ContractDate = null;
        FileSha256 = null;
        FileStoragePath = null;
        FileSizeBytes = null;
        LastReturnReason = reason.Trim().Length > 1000 ? reason.Trim()[..1000] : reason.Trim();
        Signatures.Clear();
    }
}

/// <summary>
/// ЭЦП стороны договора: CMS (PKCS#7) в формате NCALayer, открепленная от данных.
/// Подписаны байты PDF с хешем SignedSha256. Данные сертификата сохраняются для отображения и аудита.
/// </summary>
public class ContractSignature
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ContractId { get; set; }
    public Contract? Contract { get; set; }
    public int ContractVersion { get; set; }
    public ContractPartyRole Party { get; set; }

    public Guid SignerUserId { get; set; }
    public required string SignerName { get; set; }
    public required string SignerIin { get; set; }
    public string? OrganizationName { get; set; }
    public string? OrganizationBin { get; set; }

    public required string CertificateSerial { get; set; }
    public required string CertificateIssuer { get; set; }
    public DateTime CertificateNotBefore { get; set; }
    public DateTime CertificateNotAfter { get; set; }
    public required string KeyAlgorithm { get; set; }

    public required string SignedSha256 { get; set; }
    public required string CmsBase64 { get; set; }
    public DateTime SignedAt { get; set; }
}
