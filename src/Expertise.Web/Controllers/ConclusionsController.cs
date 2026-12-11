using System.Text;
using System.Text.Json;
using Expertise.Domain.Cases;
using Expertise.Domain.Common;
using Expertise.Domain.Conclusions;
using Expertise.Infrastructure.Audit;
using Expertise.Infrastructure.Conclusions;
using Expertise.Infrastructure.Identity;
using Expertise.Infrastructure.Notifications;
using Expertise.Web.Security;
using Expertise.Infrastructure.Persistence;
using Expertise.Infrastructure.Signing;
using Expertise.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Expertise.Web.Controllers;

/// <summary>Формирование и подписание заключения (п. 5.4 ТЗ).</summary>
public class ConclusionsController(
    AppDbContext db,
    ICurrentUser currentUser,
    IAuditService audit,
    SignatureService signatures,
    UserManager<AppUser> userManager,
    SignInManager<AppUser> signInManager,
    Notifier notify,
    TimeProvider clock) : Controller
{
    private const string Managers = $"{Roles.GroupLead},{Roles.OrgAdmin}";
    private const string Signers = $"{Roles.GroupLead},{Roles.Signer}";

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    // ================= Черновик =================

    [Authorize(Roles = Managers)]
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Create(Guid caseId) => OnCase(caseId, async c =>
    {
        if (!IsExpertOrgOf(c)) return Deny;
        var names = await UserNamesAsync(c);
        var conclusion = c.CreateConclusion(ConclusionResult.Positive, ConclusionDocument.DraftText(c, names), Now);
        return ($"Conclusion.Create", conclusion.Id, $"v{conclusion.VersionNumber}",
            "Черновик заключения сформирован по итогам разделов. Проверьте текст и направьте на подписание.");
    });

    [Authorize(Roles = Managers)]
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Save(Guid conclusionId, ConclusionResult result, string? text) =>
        OnConclusion(conclusionId, (c, k) =>
        {
            if (!IsExpertOrgOf(c)) return Task.FromResult(Deny);
            k.Edit(result, text ?? "");
            return Task.FromResult(Ok("Conclusion.Edit", k, $"result={result}", "Черновик сохранён."));
        });

    [Authorize(Roles = Managers)]
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> SendToSigning(Guid conclusionId) => OnConclusion(conclusionId, async (c, k) =>
    {
        if (!IsExpertOrgOf(c)) return Deny;

        var missing = ConclusionDocument.ValidateRequisites(c, k);
        if (missing.Count > 0)
            throw new DomainException("Не хватает обязательных реквизитов: " + string.Join(" ", missing));

        var snapshot = ConclusionDocument.BuildSnapshot(c, k, await UserNamesAsync(c), Now);
        var sha = SignatureService.Sha256Hex(snapshot);
        k.FreezeForSigning(snapshot, sha);
        notify.ToUser(c.GroupLeadUserId, $"Заключение по делу {c.Project!.RegistrationNumber} ожидает вашей подписи",
            $"Версия {k.VersionNumber}, результат: {k.Result.DisplayName()}.", Notifier.CaseLink(c.Id, "conclusion"));
        await notify.ToRolesAsync(c.ExpertOrganizationId, [Roles.Signer],
            $"Заключение по делу {c.Project.RegistrationNumber} ожидает вашей подписи",
            $"Версия {k.VersionNumber}, результат: {k.Result.DisplayName()}.", Notifier.CaseLink(c.Id, "conclusion"));
        return Ok("Conclusion.SendToSigning", k, $"sha256={sha}",
            "Содержимое зафиксировано, заключение направлено на подписание.");
    });

    [Authorize(Roles = $"{Managers},{Roles.Signer}")]
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> ReturnToDraft(Guid conclusionId, string? reason) => OnConclusion(conclusionId, (c, k) =>
    {
        if (!IsExpertOrgOf(c)) return Task.FromResult(Deny);
        if (string.IsNullOrWhiteSpace(reason))
            throw new DomainException("Укажите причину возврата на доработку.");

        var revoked = k.Signatures.Count;
        var signedBy = k.Signatures.Select(s => (Guid?)s.SignerUserId).ToList();
        k.ReturnToDraft();
        notify.ToUsers(signedBy.Append(c.GroupLeadUserId),
            $"Заключение по делу {c.Project!.RegistrationNumber} возвращено на доработку",
            $"Причина: {reason}" + (revoked > 0 ? $" Аннулировано подписей: {revoked}." : ""),
            Notifier.CaseLink(c.Id, "conclusion"));
        return Task.FromResult(Ok("Conclusion.ReturnToDraft", k,
            $"причина: {reason}; аннулировано подписей: {revoked}", "Заключение возвращено на доработку."));
    });

    // ================= Подписание =================

    [Authorize(Roles = Signers)]
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Sign(Guid conclusionId, string? password) => OnConclusion(conclusionId, async (c, k) =>
    {
        if (!IsExpertOrgOf(c)) return Deny;

        // Полномочия: руководитель именно этой группы или подписант организации.
        var role = currentUser.IsInRole(Roles.GroupLead) && c.GroupLeadUserId == currentUser.UserId ? Roles.GroupLead
            : currentUser.IsInRole(Roles.Signer) ? Roles.Signer
            : null;
        if (role is null)
            throw new DomainException("Подписать может руководитель этой экспертной группы или подписант организации.");

        // Повторный ввод пароля — аналог PIN-кода ключа ЭЦП.
        var user = await userManager.FindByIdAsync(currentUser.UserId!.ToString()!)
                   ?? throw new DomainException("Пользователь не найден.");
        var check = await signInManager.CheckPasswordSignInAsync(user, password ?? "", lockoutOnFailure: true);
        if (!check.Succeeded)
        {
            await audit.RecordAsync("Conclusion.SignFailed", nameof(Conclusion), k.Id.ToString(), "неверный пароль");
            throw new DomainException(check.IsLockedOut
                ? "Учётная запись заблокирована после нескольких неверных попыток."
                : "Неверный пароль. Подпись не поставлена.");
        }

        var signed = await signatures.SignAsync(user.Id, k.ContentSnapshot
            ?? throw new DomainException("Заключение не направлено на подписание."));

        var completed = k.AddSignature(new Signature
        {
            SignerUserId = user.Id,
            SignerName = user.FullName,
            SignerRole = role,
            SignedSha256 = k.ContentSha256!,
            SignatureBase64 = signed.SignatureBase64,
            PublicKeyPem = signed.PublicKeyPem,
            KeyThumbprint = signed.Thumbprint,
            SignedAt = Now
        }, Now);

        if (completed)
        {
            c.CompleteSigning();
            notify.ToUser(c.GroupLeadUserId, $"Заключение по делу {c.Project!.RegistrationNumber} подписано",
                "Можно отправлять его в Портал.", Notifier.CaseLink(c.Id, "portal"));
            await notify.ToRolesAsync(c.CustomerOrganizationId, [Roles.Customer],
                $"Подписано заключение по проекту {c.Project.RegistrationNumber}",
                $"Результат экспертизы: {k.Result.DisplayName()}.", Notifier.CaseLink(c.Id, "conclusion"));
        }
        else if (role == Roles.GroupLead)
            await notify.ToRolesAsync(c.ExpertOrganizationId, [Roles.Signer],
                $"Руководитель группы подписал заключение {c.Project!.RegistrationNumber} — нужна ваша подпись",
                null, Notifier.CaseLink(c.Id, "conclusion"));
        else
            notify.ToUser(c.GroupLeadUserId,
                $"Подписант подписал заключение {c.Project!.RegistrationNumber} — нужна ваша подпись",
                null, Notifier.CaseLink(c.Id, "conclusion"));

        return Ok("Conclusion.Sign", k, $"{Roles.DisplayName(role)}; ключ {signed.Thumbprint}",
            completed
                ? "Подпись поставлена. Собраны все обязательные подписи — заключение подписано."
                : "Подпись поставлена. Ожидается подпись второго подписанта.");
    });

    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Verify(Guid conclusionId) => OnConclusion(conclusionId, async (c, k) =>
    {
        var result = await signatures.VerifyAsync(k);
        if (!result.HasContent)
            throw new DomainException("Заключение ещё не направлено на подписание — проверять нечего.");

        var report = result.IsValid
            ? $"Проверка пройдена: хеш содержимого совпадает, подписей — {result.Signatures.Count}, все действительны."
            : $"ПРОВЕРКА НЕ ПРОЙДЕНА: хеш {(result.HashMatches ? "совпадает" : "НЕ совпадает — содержимое изменено")}; " +
              $"недействительных подписей: {result.Signatures.Count(s => !s.IsOk)}.";

        if (!result.IsValid)
        {
            await audit.RecordAsync("Conclusion.VerifyFailed", nameof(Conclusion), k.Id.ToString(), report);
            throw new DomainException(report);
        }
        return Ok("Conclusion.Verify", k, "ok", report);
    });

    // ================= Исправление =================

    [Authorize(Roles = Managers)]
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Correct(Guid caseId) => OnCase(caseId, async c =>
    {
        if (!IsExpertOrgOf(c)) return Deny;
        if (await db.PortalMessages.AnyAsync(m => m.ExpertCaseId == c.Id && m.Status == Domain.Integration.PortalMessageStatus.Pending))
            throw new DomainException("Заключение уже отправляется в Портал — исправить его нельзя.");
        var previous = c.CurrentConclusion;
        var draft = c.StartCorrection(Now);
        return (("Conclusion.Correct", draft.Id,
            $"v{previous?.VersionNumber} заменена, создана v{draft.VersionNumber}",
            $"Создана версия {draft.VersionNumber}. Подписанная версия {previous?.VersionNumber} сохранена в истории."));
    });

    // ================= Печатная форма и пакет =================

    public async Task<IActionResult> Print(Guid conclusionId)
    {
        var (c, k) = await FindAsync(conclusionId);
        if (c is null || k is null)
            return NotFound();

        // Для черновика показываем предварительный снимок, он нигде не сохраняется.
        var snapshot = k.ContentSnapshot ?? ConclusionDocument.BuildSnapshot(c, k, await UserNamesAsync(c), Now);
        var model = new ConclusionPrintViewModel(k, ConclusionDocument.Parse(snapshot)!,
            k.ContentSnapshot is null ? null : await signatures.VerifyAsync(k));

        await audit.RecordAsync("Conclusion.Print", nameof(Conclusion), k.Id.ToString());
        return View(model);
    }

    /// <summary>
    /// Подписанный пакет: точная строка содержимого + подписи и открытые ключи.
    /// По нему подпись можно проверить вне системы любым инструментом с RSA/SHA-256.
    /// </summary>
    public async Task<IActionResult> Download(Guid conclusionId)
    {
        var (c, k) = await FindAsync(conclusionId);
        if (c is null || k is null || k.ContentSnapshot is null)
            return NotFound();

        var package = new
        {
            format = "НЦИС-КВЭ/ПодписанныйПакет/1.0",
            algorithm = "RSA PKCS#1 v1.5 + SHA-256 над UTF-8 байтами поля content",
            contentSha256 = k.ContentSha256,
            content = k.ContentSnapshot,
            signatures = k.Signatures.OrderBy(s => s.SignedAt).Select(s => new
            {
                signer = s.SignerName,
                role = Roles.DisplayName(s.SignerRole),
                signedAtUtc = s.SignedAt,
                keyThumbprint = s.KeyThumbprint,
                publicKeyPem = s.PublicKeyPem,
                signatureBase64 = s.SignatureBase64
            })
        };

        await audit.RecordAsync("Conclusion.Download", nameof(Conclusion), k.Id.ToString());
        var json = JsonSerializer.SerializeToUtf8Bytes(package, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        return File(json, "application/json", $"{c.Project!.RegistrationNumber}-заключение-v{k.VersionNumber}.json");
    }

    // ================= Вспомогательное =================

    private static readonly (string, Guid, string?, string) Deny = ("", Guid.Empty, null, "");

    private static (string, Guid, string?, string) Ok(string action, Conclusion k, string? details, string message) =>
        (action, k.Id, details, message);

    /// <summary>Действие над делом: аудит + сохранение одной транзакцией, ошибки правил — сообщением.</summary>
    private async Task<IActionResult> OnCase(Guid caseId,
        Func<ExpertCase, Task<(string Action, Guid EntityId, string? Details, string Message)>> work)
    {
        var c = await db.LoadCaseAsync(caseId);
        if (c is null)
            return NotFound();

        (string Action, Guid EntityId, string? Details, string Message) outcome;
        try
        {
            outcome = await work(c);
        }
        catch (DomainException ex)
        {
            TempData["Error"] = ex.Message;
            return BackToCase(caseId);
        }

        if (outcome.Action == "")
            return Forbid();

        await audit.RecordAsync(outcome.Action, nameof(Conclusion), outcome.EntityId.ToString(), outcome.Details);
        TempData["Success"] = outcome.Message;
        return BackToCase(caseId);
    }

    private async Task<IActionResult> OnConclusion(Guid conclusionId,
        Func<ExpertCase, Conclusion, Task<(string Action, Guid EntityId, string? Details, string Message)>> work)
    {
        // Фильтр изоляции: чужое заключение не найдётся.
        var caseId = await db.Conclusions.Where(k => k.Id == conclusionId)
            .Select(k => (Guid?)k.ExpertCaseId).FirstOrDefaultAsync();
        if (caseId is null)
            return NotFound();
        return await OnCase(caseId.Value, c => work(c, c.Conclusions.Single(k => k.Id == conclusionId)));
    }

    private async Task<(ExpertCase?, Conclusion?)> FindAsync(Guid conclusionId)
    {
        var caseId = await db.Conclusions.Where(k => k.Id == conclusionId)
            .Select(k => (Guid?)k.ExpertCaseId).FirstOrDefaultAsync();
        if (caseId is null)
            return (null, null);
        var c = await db.LoadCaseAsync(caseId.Value);
        var k = c?.Conclusions.FirstOrDefault(k => k.Id == conclusionId);

        // Заказчик видит заключение только после подписания — черновик и документ
        // на подписании остаются внутренним делом экспертной организации.
        if (c is not null && k is not null && !IsExpertOrgOf(c) && !IsVisibleToCustomer(k))
            return (null, null);
        return (c, k);
    }

    private static bool IsVisibleToCustomer(Conclusion k) =>
        k.Status is ConclusionStatus.Signed or ConclusionStatus.Superseded;

    private IActionResult BackToCase(Guid caseId) =>
        RedirectToAction("Details", "Cases", new { id = caseId }, "conclusion");

    private bool IsExpertOrgOf(ExpertCase c) => c.ExpertOrganizationId == currentUser.OrganizationId;

    private async Task<Dictionary<Guid, string>> UserNamesAsync(ExpertCase c)
    {
        var ids = c.Sections.Where(s => s.ExpertUserId != null).Select(s => s.ExpertUserId!.Value).ToHashSet();
        if (c.GroupLeadUserId is { } lead) ids.Add(lead);
        return await db.Users.Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName);
    }
}
