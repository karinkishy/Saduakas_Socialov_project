using Expertise.Infrastructure.Eds;
using Expertise.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Expertise.Web.Controllers;

/// <summary>
/// Учебный удостоверяющий центр и эмулятор NCALayer. Работает ТОЛЬКО в режиме разработки
/// при Eds:AllowTestCa = true, иначе все адреса отвечают 404.
/// </summary>
[AllowAnonymous]
public class DevEdsController(EdsTestCa ca, IWebHostEnvironment env, IOptions<EdsOptions> options, AppDbContext db) : Controller
{
    public static bool IsEnabled(IWebHostEnvironment env, EdsOptions options) => env.IsDevelopment() && options.AllowTestCa;

    public override void OnActionExecuting(ActionExecutingContext context)
    {
        if (!IsEnabled(env, options.Value))
            context.Result = NotFound();
    }

    public async Task<IActionResult> Index()
    {
        await EnsureDemoKeysAsync();
        return View(ca.List());
    }

    [HttpPost, ValidateAntiForgeryToken]
    public IActionResult Create(string? fullName, string? iin, string? bin, string? organization, string? email, string? label, bool authKey = true)
    {
        if (string.IsNullOrWhiteSpace(fullName) || fullName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).Length < 2)
            TempData["Error"] = "Укажите ФИО: хотя бы фамилию и имя.";
        else if (!string.IsNullOrWhiteSpace(iin) && !KzIdNumber.IsValid(iin.Trim()))
            TempData["Error"] = "ИИН некорректен (12 цифр с контрольной). Оставьте поле пустым — система сгенерирует корректный.";
        else if (!string.IsNullOrWhiteSpace(bin) && !(bin.Trim().Length == 12 && bin.Trim().All(char.IsAsciiDigit)))
            TempData["Error"] = "БИН — 12 цифр.";
        else
        {
            var key = ca.Issue(new TestKeyRequest(fullName.Trim(), iin, bin, organization, email, label, authKey));
            TempData["Success"] = $"Тестовый ключ «{key.Label}» выпущен.";
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public IActionResult Delete(string id)
    {
        if (ca.Delete(id))
            TempData["Success"] = "Ключ удалён.";
        else
            TempData["Error"] = "Ключ не найден.";
        return RedirectToAction(nameof(Index));
    }

    /// <summary>Контейнер .p12 для загрузки в настоящий NCALayer.</summary>
    public IActionResult Download(string id) =>
        ca.Get(id) is { } key
            ? File(ca.ExportPkcs12(key), "application/x-pkcs12", $"AUTH_RSA256_{key.Iin}.p12")
            : NotFound();

    public IActionResult RootCertificate() =>
        File(System.Text.Encoding.ASCII.GetBytes(ca.RootPem), "application/x-x509-ca-cert", "kvs-test-ca.crt");

    public async Task<IActionResult> Keys()
    {
        await EnsureDemoKeysAsync();
        return Json(ca.List().Select(k => new { k.Id, k.Label, k.FullName, k.Iin, k.Bin, k.Organization, k.AuthKey }));
    }

    public record SignRequest(string KeyId, string Xml);
    public record SignCmsRequest(string KeyId, string Data);

    /// <summary>Эмулятор NCALayer для документов: открепленная CMS-подпись над данными (Base64).</summary>
    [HttpPost]
    [RequestSizeLimit(20 * 1024 * 1024)]
    public IActionResult SignCms([FromBody] SignCmsRequest request)
    {
        if (request.Data is null || ca.Get(request.KeyId) is not { } key)
            return BadRequest();
        byte[] data;
        try { data = Convert.FromBase64String(request.Data); }
        catch (FormatException) { return BadRequest(); }
        return Json(new { cms = Convert.ToBase64String(ca.SignCms(key, data)) });
    }

    /// <summary>Эмулятор NCALayer: подписывает XML выбранным тестовым ключом так же, как это сделал бы NCALayer.</summary>
    [HttpPost]
    public IActionResult Sign([FromBody] SignRequest request)
    {
        if (request.Xml is null || request.Xml.Length > EdsVerifier.MaxXmlLength || ca.Get(request.KeyId) is not { } key)
            return BadRequest();
        return Json(new { signedXml = ca.SignXml(key, request.Xml) });
    }

    private async Task EnsureDemoKeysAsync()
    {
        var orgs = (await db.Organizations.Select(o => new { o.Bin, o.Name }).ToListAsync()).Select(o => (o.Bin, o.Name)).ToList();
        ca.EnsureDemoKeys(orgs);
        ca.EnsureSigningDemoKeys(orgs);
    }
}
