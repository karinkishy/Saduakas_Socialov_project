using System.Text.Json;
using Expertise.Domain.Common;
using Expertise.Infrastructure.Audit;
using Expertise.Infrastructure.Eds;
using Expertise.Infrastructure.Identity;
using Expertise.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;

namespace Expertise.Web.Controllers;

/// <summary>
/// Вход, регистрация и привязка ключа по ЭЦП через NCALayer.
/// Браузер получает одноразовый XML-«вызов», подписывает его ключом в NCALayer,
/// сервер проверяет подпись и сертификат (<see cref="EdsVerifier"/>) и только тогда доверяет
/// ФИО, ИИН и БИН из сертификата.
/// </summary>
public partial class AccountController
{
    private const string PendingMessage =
        "Заявка на регистрацию ещё не одобрена администратором вашей организации. Вы получите уведомление после одобрения.";

    /// <summary>Данные сертификата между шагами регистрации хранятся в защищённом «талоне» на 15 минут.</summary>
    private ITimeLimitedDataProtector Tickets =>
        dataProtection.CreateProtector("Expertise.EdsRegistration.v1").ToTimeLimitedDataProtector();

    [AllowAnonymous]
    [HttpGet]
    public IActionResult EdsChallenge(string purpose)
    {
        if (!EdsPurpose.IsKnown(purpose))
            return BadRequest();
        if (purpose == EdsPurpose.Bind && User.Identity?.IsAuthenticated != true)
            return Unauthorized();
        Response.Headers.CacheControl = "no-store";
        return Json(new { xml = edsChallenges.Create(purpose) });
    }

    // ---------------- Вход по ЭЦП ----------------

    [AllowAnonymous]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> LoginEds(string? signedXml, string? returnUrl)
    {
        var model = new LoginViewModel { ReturnUrl = returnUrl };
        var check = await eds.VerifyAsync(signedXml, EdsPurpose.Login);
        if (!check.Ok)
        {
            await audit.RecordAsync("Auth.EdsLoginFailed", details: check.Error, actor: new AuditActor(null, null, null));
            ModelState.AddModelError("", check.Error!);
            return View(nameof(Login), model);
        }

        var id = check.Identity!;
        var user = await edsAccounts.FindForLoginAsync(id);
        if (user is null)
        {
            await audit.RecordAsync("Auth.EdsLoginFailed", details: $"ключ не привязан: ИИН {id.MaskedIin}, БИН {id.Bin ?? "—"}",
                actor: new AuditActor(null, null, id.FullName));
            ModelState.AddModelError("", id.IsLegalEntity
                ? "Учётная запись с этим ключом не найдена. Зарегистрируйтесь по ЭЦП или привяжите ключ в профиле, войдя по паролю."
                : "Для входа нужен ключ сотрудника организации (в сертификате должен быть БИН).");
            return View(nameof(Login), model);
        }
        if (user.PendingApproval)
        {
            ModelState.AddModelError("", PendingMessage);
            return View(nameof(Login), model);
        }
        if (await userManager.IsLockedOutAsync(user))
        {
            await audit.RecordAsync("Auth.LockedOut", details: "вход по ЭЦП", actor: new AuditActor(user.Id, user.OrganizationId, user.FullName));
            ModelState.AddModelError("", user.LockoutEnd > DateTimeOffset.UtcNow.AddYears(50)
                ? "Учётная запись заблокирована администратором организации."
                : "Учётная запись временно заблокирована. Попробуйте через 5 минут.");
            return View(nameof(Login), model);
        }

        await signInManager.SignInAsync(user, isPersistent: false, authenticationMethod: "eds");
        await audit.RecordAsync("Auth.LoginEds", details: $"сертификат {id.CertificateSerial}",
            actor: new AuditActor(user.Id, user.OrganizationId, user.FullName));
        return LocalRedirect(Url.IsLocalUrl(returnUrl) ? returnUrl! : "/");
    }

    // ---------------- Регистрация по ЭЦП ----------------

    [AllowAnonymous]
    [HttpGet]
    public IActionResult Register() =>
        User.Identity?.IsAuthenticated == true ? LocalRedirect("/") : View();

    /// <summary>Шаг 1: проверить подпись и показать, что система прочитала из сертификата.</summary>
    [AllowAnonymous]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Register(string? signedXml)
    {
        var check = await eds.VerifyAsync(signedXml, EdsPurpose.Register);
        if (!check.Ok)
        {
            ModelState.AddModelError("", check.Error!);
            return View();
        }

        var id = check.Identity!;
        var plan = await edsAccounts.PlanAsync(id);
        var model = new RegisterConfirmViewModel
        {
            Identity = id,
            Plan = plan,
            Email = id.Email ?? "",
            Ticket = plan.CanRegister ? Tickets.Protect(JsonSerializer.Serialize(id), TimeSpan.FromMinutes(15)) : ""
        };
        return View("RegisterConfirm", model);
    }

    /// <summary>Шаг 2: e-mail и пароль → учётная запись.</summary>
    [AllowAnonymous]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RegisterComplete(RegisterConfirmViewModel model)
    {
        EdsIdentity id;
        try
        {
            id = JsonSerializer.Deserialize<EdsIdentity>(Tickets.Unprotect(model.Ticket))!;
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or JsonException or ArgumentException)
        {
            TempData["Error"] = "Время на регистрацию истекло. Подпишите запрос ключом ЭЦП ещё раз.";
            return RedirectToAction(nameof(Register));
        }

        model.Identity = id;
        model.Plan = await edsAccounts.PlanAsync(id);
        if (!ModelState.IsValid)
            return View("RegisterConfirm", model);

        EdsRegistrationResult result;
        try
        {
            result = await edsAccounts.RegisterAsync(id, model.Email, model.Password);
        }
        catch (DomainException ex)
        {
            ModelState.AddModelError("", ex.Message);
            return View("RegisterConfirm", model);
        }

        var user = result.User;
        await audit.RecordAsync("Auth.EdsRegister", "User", user.Id.ToString(),
            $"{result.Plan.Kind}; ИИН {id.MaskedIin}; БИН {id.Bin}; сертификат {id.CertificateSerial}",
            new AuditActor(user.Id, user.OrganizationId, user.FullName));

        if (result.PendingApproval)
            return View("RegisterPending", model);

        await signInManager.SignInAsync(user, isPersistent: false, authenticationMethod: "eds");
        TempData["Success"] = result.Plan.Kind == EdsRegistrationKind.NewCustomerOrganization
            ? $"Организация {result.Plan.Organization?.Name ?? id.OrganizationName} и ваша учётная запись зарегистрированы."
            : "Регистрация завершена. Добро пожаловать!";
        return LocalRedirect("/");
    }

    // ---------------- Профиль: привязка ключа ----------------

    [HttpGet]
    public async Task<IActionResult> Security()
    {
        var user = await userManager.GetUserAsync(User);
        return user is null ? RedirectToAction(nameof(Login)) : View(user);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> BindEds(string? signedXml)
    {
        var user = await userManager.GetUserAsync(User);
        if (user is null)
            return RedirectToAction(nameof(Login));

        var check = await eds.VerifyAsync(signedXml, EdsPurpose.Bind);
        if (!check.Ok)
        {
            TempData["Error"] = check.Error;
            return RedirectToAction(nameof(Security));
        }
        try
        {
            await edsAccounts.BindAsync(user, check.Identity!);
        }
        catch (DomainException ex)
        {
            TempData["Error"] = ex.Message;
            return RedirectToAction(nameof(Security));
        }

        await audit.RecordAsync("Auth.EdsBind", "User", user.Id.ToString(),
            $"ИИН {check.Identity!.MaskedIin}; сертификат {check.Identity.CertificateSerial}");
        TempData["Success"] = "Ключ привязан. Теперь можно входить по ЭЦП без пароля.";
        return RedirectToAction(nameof(Security));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UnbindEds()
    {
        var user = await userManager.GetUserAsync(User);
        if (user is null)
            return RedirectToAction(nameof(Login));
        await edsAccounts.UnbindAsync(user);
        await audit.RecordAsync("Auth.EdsUnbind", "User", user.Id.ToString());
        TempData["Success"] = "Ключ ЭЦП отвязан. Вход — только по паролю.";
        return RedirectToAction(nameof(Security));
    }
}
