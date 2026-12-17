using Expertise.Domain.Common;
using Expertise.Domain.Contracts;
using Expertise.Infrastructure.Audit;
using Expertise.Infrastructure.Contracts;
using Expertise.Infrastructure.Eds;
using Expertise.Infrastructure.Persistence;
using Expertise.Web.Models;
using Microsoft.AspNetCore.Mvc;

namespace Expertise.Web.Controllers;

/// <summary>
/// Договор на проведение экспертизы: автоматическое составление на казахском и русском языках,
/// PDF, подписание ЭЦП обеими сторонами через NCALayer, проверка подписей и выгрузка пакета.
/// </summary>
public class ContractsController(ContractService contracts, AppDbContext db, IAuditService audit) : Controller
{
    public async Task<IActionResult> Project(Guid id)
    {
        var (project, contract) = await contracts.ForProjectAsync(id);
        if (project is null)
            return NotFound();
        return View(new ContractPageViewModel(project, contract,
            contract is not null && contracts.IsExecutorManager(contract),
            contract is not null && contracts.IsCustomer(contract),
            contracts.IsExecutorManager(project.ExpertOrganizationId),
            contract is not null && contracts.CanSign(contract),
            contract is null ? null : contracts.SigningParty(contract),
            contract is not null && contracts.CanReturn(contract)));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(Guid projectId)
    {
        var (project, _) = await contracts.ForProjectAsync(projectId);
        if (project is null)
            return NotFound();
        return await Run(projectId, async () =>
        {
            var c = await contracts.CreateAsync(project);
            await audit.RecordAsync("Contract.Create", nameof(Contract), c.Id.ToString(), c.Number);
            TempData["Success"] = "Договор составлен: реквизиты сторон подставлены автоматически. Проверьте их и укажите стоимость.";
        });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Save(Guid id, ContractFormModel form, string? then) => OnContract(id, async (p, c) =>
    {
        contracts.Save(c, form.ToInput());
        if (then == "send")
        {
            await contracts.FreezeAsync(c, p);
            await audit.RecordAsync("Contract.Send", nameof(Contract), c.Id.ToString(), $"{c.Number}; ред. {c.Version}; sha256={c.FileSha256}");
            TempData["Success"] = "Договор сформирован на казахском и русском языках и направлен сторонам на подпись ЭЦП.";
        }
        else
        {
            await audit.RecordAsync("Contract.Edit", nameof(Contract), c.Id.ToString(), c.Number);
            TempData["Success"] = "Черновик договора сохранён.";
        }
    });

    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Return(Guid id, string? reason) => OnContract(id, async (_, c) =>
    {
        var revoked = c.Signatures.Count;
        await contracts.ReturnAsync(c, reason);
        await audit.RecordAsync("Contract.Return", nameof(Contract), c.Id.ToString(),
            $"{c.Number}; аннулировано подписей: {revoked}; причина: {reason}");
        TempData["Success"] = "Договор возвращён на доработку." + (revoked > 0 ? " Поставленные подписи аннулированы." : "");
    });

    /// <summary>Данные для NCALayer: подлинник PDF в Base64 и его SHA-256.</summary>
    [HttpGet]
    public async Task<IActionResult> SignData(Guid id)
    {
        if (await contracts.FindAsync(id) is not { } found || found.Contract.FileStoragePath is null)
            return NotFound();
        Response.Headers.CacheControl = "no-store";
        var bytes = await contracts.FileAsync(found.Contract);
        return Json(new { data = Convert.ToBase64String(bytes), sha256 = found.Contract.FileSha256 });
    }

    [HttpPost, ValidateAntiForgeryToken]
    [RequestSizeLimit(4 * 1024 * 1024)]
    public Task<IActionResult> Sign(Guid id, string? cms, string? sha256) => OnContract(id, async (_, c) =>
    {
        try
        {
            var (s, completed) = await contracts.SignAsync(c, cms, sha256);
            await audit.RecordAsync("Contract.Sign", nameof(Contract), c.Id.ToString(),
                $"{c.Number}; {s.Party}; ИИН {KzIdNumber.Mask(s.SignerIin)}; БИН {s.OrganizationBin}; сертификат {s.CertificateSerial}");
            TempData["Success"] = completed
                ? "Подпись ЭЦП принята. Договор подписан обеими сторонами и вступил в силу."
                : "Подпись ЭЦП принята. Ожидается подпись второй стороны.";
        }
        catch (DomainException ex)
        {
            await audit.RecordAsync("Contract.SignFailed", nameof(Contract), c.Id.ToString(), ex.Message);
            throw;
        }
    });

    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Verify(Guid id) => OnContract(id, async (_, c) =>
    {
        var r = await contracts.VerifyAsync(c);
        if (c.Signatures.Count == 0)
            throw new DomainException("Подписей ещё нет — проверять нечего.");
        var report = r.IsValid
            ? $"Проверка пройдена: файл не изменён (SHA-256 совпадает), подписей — {r.Signatures.Count}, все действительны."
            : "ПРОВЕРКА НЕ ПРОЙДЕНА: " + (r.FileIntact ? "" : "файл договора изменён; ") +
              string.Join("; ", r.Signatures.Where(s => !s.Valid).Select(s => $"{s.Signature.SignerName}: {s.Error}"));
        await audit.RecordAsync(r.IsValid ? "Contract.Verify" : "Contract.VerifyFailed", nameof(Contract), c.Id.ToString(), report);
        if (!r.IsValid)
            throw new DomainException(report);
        TempData["Success"] = report;
    });

    /// <summary>
    /// PDF: черновик — предпросмотр на лету; после формирования — подлинник (именно его подписывают).
    /// signed=true — подлинник + лист сведений об ЭЦП (для печати и ознакомления).
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Pdf(Guid id, bool download = false, bool signed = false)
    {
        if (await contracts.FindAsync(id) is not { } found)
            return NotFound();
        var (p, c) = found;
        byte[] bytes;
        var name = ContractPdf.FileName(c);
        if (c.FileStoragePath is null)
            bytes = ContractService.Preview(c, p);
        else if (signed)
        {
            bytes = ContractPdf.Render(c, p, c.Signatures);
            name = name.Replace(".pdf", "-с-листом-ЭЦП.pdf");
        }
        else
            bytes = await contracts.FileAsync(c);

        if (download)
            await audit.RecordAsync("Contract.Download", nameof(Contract), c.Id.ToString(), name);
        Response.Headers.XContentTypeOptions = "nosniff";
        return download ? File(bytes, "application/pdf", name) : File(bytes, "application/pdf");
    }

    [HttpGet]
    public async Task<IActionResult> SignatureFile(Guid id, Guid signatureId)
    {
        if (await contracts.FindAsync(id) is not { } found || found.Contract.Signatures.FirstOrDefault(s => s.Id == signatureId) is not { } s)
            return NotFound();
        return File(Convert.FromBase64String(s.CmsBase64), "application/pkcs7-signature", ContractService.SignatureFileName(found.Contract, s));
    }

    [HttpGet]
    public async Task<IActionResult> Package(Guid id)
    {
        if (await contracts.FindAsync(id) is not { } found || found.Contract.FileStoragePath is null)
            return NotFound();
        var zip = await contracts.PackageAsync(found.Contract, found.Project);
        await audit.RecordAsync("Contract.Package", nameof(Contract), found.Contract.Id.ToString(), found.Contract.Number);
        return File(zip, "application/zip", $"Шарт-Договор-{found.Contract.Number.Replace('/', '-')}-ЭЦП.zip");
    }

    private async Task<IActionResult> OnContract(Guid id, Func<Domain.Projects.Project, Contract, Task> action)
    {
        if (await contracts.FindAsync(id) is not { } found)
            return NotFound();
        return await Run(found.Project.Id, () => action(found.Project, found.Contract));
    }

    private async Task<IActionResult> Run(Guid projectId, Func<Task> action)
    {
        try
        {
            await action();
            await db.SaveChangesAsync();
        }
        catch (DomainException ex)
        {
            TempData["Error"] = ex.Message;
        }
        return RedirectToAction(nameof(Project), new { id = projectId });
    }
}
