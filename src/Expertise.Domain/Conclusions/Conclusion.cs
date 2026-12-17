using System.ComponentModel.DataAnnotations;
using Expertise.Domain.Cases;
using Expertise.Domain.Common;

namespace Expertise.Domain.Conclusions;

public enum ConclusionResult
{
    [Display(Name = "Положительное")] Positive,
    [Display(Name = "Отрицательное")] Negative
}

public enum ConclusionStatus
{
    [Display(Name = "Черновик")] Draft,
    [Display(Name = "На подписании")] OnSigning,
    [Display(Name = "Подписано")] Signed,
    [Display(Name = "Заменено новой версией")] Superseded
}

/// <summary>
/// Экспертное заключение (п. 5.4 ТЗ).
/// Жизненный цикл: черновик → на подписании (содержимое «заморожено», посчитан SHA-256) →
/// подписано всеми обязательными подписантами. Подписанную версию изменить нельзя —
/// исправление делается новой версией, а старая получает статус «Заменено».
/// </summary>
public class Conclusion : IOrganizationScoped
{
    /// <summary>Обязательный состав подписантов: руководитель экспертной группы и руководитель организации.</summary>
    public static readonly string[] RequiredSignerRoles = [Roles.GroupLead, Roles.Signer];

    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ExpertCaseId { get; set; }
    public ExpertCase? ExpertCase { get; set; }

    public int VersionNumber { get; set; } = 1;
    public ConclusionResult Result { get; private set; }
    public string Text { get; private set; } = "";
    public ConclusionStatus Status { get; private set; } = ConclusionStatus.Draft;

    /// <summary>
    /// «Замороженный» документ заключения (JSON с реквизитами проекта, результатом и текстом).
    /// Подписывается именно эта строка, поэтому проверить подпись можно в любой момент.
    /// </summary>
    public string? ContentSnapshot { get; private set; }

    /// <summary>SHA-256 снимка — доказательство целостности.</summary>
    public string? ContentSha256 { get; private set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? SignedAt { get; private set; }

    public Guid ExpertOrganizationId { get; set; }
    public Guid CustomerOrganizationId { get; set; }

    public List<Signature> Signatures { get; private set; } = [];

    public bool IsEditable => Status == ConclusionStatus.Draft;

    private Conclusion() { } // для EF Core

    public Conclusion(ExpertCase expertCase, int versionNumber, ConclusionResult result, string text, DateTime now)
    {
        ExpertCaseId = expertCase.Id;
        ExpertOrganizationId = expertCase.ExpertOrganizationId;
        CustomerOrganizationId = expertCase.CustomerOrganizationId;
        VersionNumber = versionNumber;
        CreatedAt = now;
        Edit(result, text);
    }

    public void Edit(ConclusionResult result, string text)
    {
        EnsureEditable();
        if (string.IsNullOrWhiteSpace(text))
            throw new DomainException("Текст заключения не может быть пустым.");
        Result = result;
        Text = text.Trim();
    }

    public void EnsureEditable()
    {
        if (!IsEditable)
            throw new DomainException("Заключение на подписании или подписано — изменить его нельзя. Исправление — через новую версию.");
    }

    /// <summary>Зафиксировать содержимое и направить на подписание.</summary>
    public void FreezeForSigning(string snapshot, string sha256)
    {
        EnsureEditable();
        ContentSnapshot = snapshot;
        ContentSha256 = sha256;
        Status = ConclusionStatus.OnSigning;
    }

    /// <summary>Вернуть с подписания на доработку. Уже поставленные подписи аннулируются.</summary>
    public void ReturnToDraft()
    {
        if (Status != ConclusionStatus.OnSigning)
            throw new DomainException("Вернуть на доработку можно только заключение, находящееся на подписании.");
        Status = ConclusionStatus.Draft;
        ContentSnapshot = null;
        ContentSha256 = null;
        Signatures.Clear();
    }

    /// <summary>Добавить подпись. Возвращает true, если собраны все обязательные подписи.</summary>
    public bool AddSignature(Signature signature, DateTime now)
    {
        if (Status != ConclusionStatus.OnSigning)
            throw new DomainException("Подписать можно только заключение, направленное на подписание.");
        if (signature.SignedSha256 != ContentSha256)
            throw new DomainException("Подпись поставлена не под текущее содержимое заключения.");
        if (!RequiredSignerRoles.Contains(signature.SignerRole))
            throw new DomainException("У пользователя нет полномочий подписывать заключение.");
        if (Signatures.Any(s => s.SignerUserId == signature.SignerUserId))
            throw new DomainException("Вы уже подписали это заключение.");
        if (Signatures.Any(s => s.SignerRole == signature.SignerRole))
            throw new DomainException("Подпись в этой роли уже поставлена.");

        signature.ConclusionId = Id;
        Signatures.Add(signature);

        if (RequiredSignerRoles.All(role => Signatures.Any(s => s.SignerRole == role)))
        {
            Status = ConclusionStatus.Signed;
            SignedAt = now;
            return true;
        }
        return false;
    }

    public void MarkSuperseded()
    {
        if (Status != ConclusionStatus.Signed)
            throw new DomainException("Заменить можно только подписанное заключение.");
        Status = ConclusionStatus.Superseded;
    }
}

public enum SignatureMethod
{
    /// <summary>Учебная подпись: ключ выдан системой, «PIN» — пароль пользователя.</summary>
    [Display(Name = "Учебная (пароль)")] Training,
    /// <summary>Настоящая ЭЦП НУЦ РК через NCALayer: CMS над байтами содержимого.</summary>
    [Display(Name = "ЭЦП (NCALayer)")] Eds
}

/// <summary>Электронная подпись заключения: учебная (RSA + SHA-256) или ЭЦП НУЦ РК через NCALayer (CMS).</summary>
public class Signature
{
    public SignatureMethod Method { get; set; } = SignatureMethod.Training;

    /// <summary>Для ЭЦП: открепленная CMS над UTF-8 байтами снимка заключения.</summary>
    public string? CmsBase64 { get; set; }
    public string? SignerIin { get; set; }
    public string? CertificateSerial { get; set; }
    public string? CertificateIssuer { get; set; }

    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ConclusionId { get; set; }
    public Conclusion? Conclusion { get; set; }

    public Guid SignerUserId { get; set; }

    /// <summary>ФИО и роль на момент подписания — сохраняются, даже если пользователя потом изменят.</summary>
    public required string SignerName { get; set; }
    public required string SignerRole { get; set; }

    public required string SignedSha256 { get; set; }
    public required string SignatureBase64 { get; set; }
    public required string PublicKeyPem { get; set; }

    /// <summary>Отпечаток открытого ключа (аналог серийного номера сертификата).</summary>
    public required string KeyThumbprint { get; set; }

    public DateTime SignedAt { get; set; }
}
