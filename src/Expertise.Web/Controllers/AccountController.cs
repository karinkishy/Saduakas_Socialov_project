using Expertise.Infrastructure.Audit;
using Expertise.Infrastructure.Eds;
using Microsoft.AspNetCore.DataProtection;
using Expertise.Infrastructure.Identity;
using Expertise.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace Expertise.Web.Controllers;

public partial class AccountController(
    SignInManager<AppUser> signInManager,
    UserManager<AppUser> userManager,
    IAuditService audit,
    EdsVerifier eds,
    EdsChallengeService edsChallenges,
    EdsAccountService edsAccounts,
    IDataProtectionProvider dataProtection) : Controller
{
    [AllowAnonymous]
    [HttpGet]
    public IActionResult Login(string? returnUrl = null) =>
        View(new LoginViewModel { ReturnUrl = returnUrl });

    [AllowAnonymous]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(LoginViewModel model)
    {
        if (!ModelState.IsValid)
            return View(model);

        var user = await userManager.FindByEmailAsync(model.Email);
        if (user is { PendingApproval: true })
        {
            ModelState.AddModelError("", PendingMessage);
            return View(model);
        }
        var result = user is null
            ? Microsoft.AspNetCore.Identity.SignInResult.Failed
            : await signInManager.PasswordSignInAsync(user, model.Password, isPersistent: false, lockoutOnFailure: true);

        if (result.Succeeded)
        {
            await audit.RecordAsync("Auth.Login", actor: new AuditActor(user!.Id, user.OrganizationId, user.FullName));
            return LocalRedirect(Url.IsLocalUrl(model.ReturnUrl) ? model.ReturnUrl! : "/");
        }

        await audit.RecordAsync(result.IsLockedOut ? "Auth.LockedOut" : "Auth.LoginFailed",
            details: $"email={model.Email}",
            actor: new AuditActor(user?.Id, user?.OrganizationId, user?.FullName));

        var blockedByAdmin = result.IsLockedOut && user?.LockoutEnd > DateTimeOffset.UtcNow.AddYears(50);
        ModelState.AddModelError("", blockedByAdmin
            ? "Учётная запись заблокирована администратором организации."
            : result.IsLockedOut
                ? "Учётная запись временно заблокирована после нескольких неудачных попыток. Попробуйте через 5 минут."
                : "Неверный e-mail или пароль.");
        return View(model);
    }

    [HttpGet]
    public IActionResult ChangePassword() => View(new ChangePasswordViewModel
    {
        IsForced = User.HasClaim(AppClaims.MustChangePassword, "1")
    });

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangePassword(ChangePasswordViewModel model)
    {
        model.IsForced = User.HasClaim(AppClaims.MustChangePassword, "1");
        if (model.NewPassword == model.CurrentPassword)
            ModelState.AddModelError(nameof(model.NewPassword), "Новый пароль должен отличаться от текущего.");
        if (!ModelState.IsValid)
            return View(model);

        var user = await userManager.GetUserAsync(User);
        if (user is null)
            return RedirectToAction(nameof(Login));

        var result = await userManager.ChangePasswordAsync(user, model.CurrentPassword, model.NewPassword);
        if (!result.Succeeded)
        {
            foreach (var e in result.Errors)
                ModelState.AddModelError(e.Code == "PasswordMismatch" ? nameof(model.CurrentPassword) : nameof(model.NewPassword), e.Description);
            return View(model);
        }

        user.MustChangePassword = false;
        await userManager.UpdateAsync(user);
        // Пароль сменился — пересоздаём cookie, иначе сеанс устареет при следующей сверке.
        await signInManager.RefreshSignInAsync(user);
        await audit.RecordAsync("Auth.PasswordChanged", "User", user.Id.ToString(),
            model.IsForced ? "смена временного пароля" : null);

        TempData["Success"] = "Пароль изменён.";
        return LocalRedirect("/");
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        await audit.RecordAsync("Auth.Logout");
        await signInManager.SignOutAsync();
        return RedirectToAction(nameof(Login));
    }

    [AllowAnonymous]
    public IActionResult AccessDenied() => View();
}
