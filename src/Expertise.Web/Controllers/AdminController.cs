using Expertise.Domain.Common;
using Expertise.Domain.Organizations;
using Expertise.Infrastructure.Admin;
using Expertise.Infrastructure.Audit;
using Expertise.Infrastructure.Notifications;
using Expertise.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Expertise.Web.Controllers;

/// <summary>
/// Администрирование: сотрудники и роли своей организации (администратор организации и Палаты),
/// правила конфликта интересов (администратор экспертной организации), реестр организаций (Палата).
/// Права дополнительно проверяет OrganizationAdminService.
/// </summary>
[Authorize(Roles = $"{Roles.OrgAdmin},{Roles.SystemAdmin}")]
public class AdminController(OrganizationAdminService admin, IAuditService audit, Notifier notify) : Controller
{
    // ================= Сотрудники =================

    public async Task<IActionResult> Index()
    {
        var org = await admin.CurrentOrganizationAsync();
        return View(new AdminStaffViewModel(org, await admin.ListStaffAsync(),
            OrganizationAdminService.AssignableRoles(org.Type), await admin.ListRegistrationRequestsAsync()));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> ApproveRegistration(Guid userId, string[]? roles) => Run(async () =>
    {
        var user = await admin.ApproveRegistrationAsync(userId, roles ?? []);
        notify.ToUser(user.Id, "Регистрация одобрена",
            $"Администратор назначил вам роли: {string.Join(", ", (roles ?? []).Select(Roles.DisplayName))}. Добро пожаловать!");
        await audit.RecordAsync("Admin.RegistrationApprove", "User", user.Id.ToString(), string.Join(", ", roles ?? []));
        TempData["Success"] = $"Заявка одобрена: {user.FullName} может войти в систему.";
    }, nameof(Index));

    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> RejectRegistration(Guid userId) => Run(async () =>
    {
        var user = await admin.RejectRegistrationAsync(userId);
        await audit.RecordAsync("Admin.RegistrationReject", "User", user.Id.ToString(), user.Email);
        TempData["Success"] = $"Заявка {user.FullName} отклонена, учётная запись удалена.";
    }, nameof(Index));

    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> CreateUser(string? fullName, string? email, string[]? roles) => Run(async () =>
    {
        var account = await admin.CreateUserAsync(fullName ?? "", email ?? "", roles ?? []);
        await audit.RecordAsync("Admin.UserCreate", "User", account.UserId.ToString(),
            $"{account.Email}; роли: {string.Join(", ", roles ?? [])}");
        ShowTemporaryPassword(account, "Сотрудник добавлен.");
    }, nameof(Index));

    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> SetRoles(Guid userId, string[]? roles) => Run(async () =>
    {
        await admin.SetRolesAsync(userId, roles ?? []);
        notify.ToUser(userId, "Администратор изменил ваши роли",
            $"Теперь у вас: {string.Join(", ", (roles ?? []).Select(Roles.DisplayName))}. Войдите в систему заново, если меню не обновилось.");
        await audit.RecordAsync("Admin.RolesChange", "User", userId.ToString(), string.Join(", ", roles ?? []));
        TempData["Success"] = "Роли сохранены. Текущий сеанс сотрудника завершится в течение минуты.";
    }, nameof(Index));

    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Block(Guid userId) => Run(async () =>
    {
        await admin.SetBlockedAsync(userId, true);
        await audit.RecordAsync("Admin.UserBlock", "User", userId.ToString());
        TempData["Success"] = "Сотрудник заблокирован: войти он не сможет, открытый сеанс завершится в течение минуты.";
    }, nameof(Index));

    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Unblock(Guid userId) => Run(async () =>
    {
        await admin.SetBlockedAsync(userId, false);
        await audit.RecordAsync("Admin.UserUnblock", "User", userId.ToString());
        TempData["Success"] = "Сотрудник разблокирован.";
    }, nameof(Index));

    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> ResetPassword(Guid userId) => Run(async () =>
    {
        var account = await admin.ResetPasswordAsync(userId);
        await audit.RecordAsync("Admin.PasswordReset", "User", userId.ToString(), account.Email);
        ShowTemporaryPassword(account, "Пароль сброшен.");
    }, nameof(Index));

    // ================= Конфликт интересов =================

    [Authorize(Roles = Roles.OrgAdmin)]
    public async Task<IActionResult> Conflicts() =>
        View(new AdminConflictsViewModel(await admin.ListConflictRulesAsync(), await admin.ExpertsAsync(),
            await admin.CustomersAsync()));

    [Authorize(Roles = Roles.OrgAdmin)]
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> AddConflict(Guid expertUserId, Guid customerOrganizationId, string? reason, bool isBlocking) => Run(async () =>
    {
        var rule = await admin.AddConflictRuleAsync(expertUserId, customerOrganizationId, reason ?? "", isBlocking);
        // Правило и запись аудита сохраняются одной транзакцией.
        await audit.RecordAsync("Admin.ConflictRuleAdd", "ConflictOfInterestRule", rule.Id.ToString(),
            $"эксперт {expertUserId}, заказчик {customerOrganizationId}, {(isBlocking ? "запрет" : "предупреждение")}: {rule.Reason}");
        TempData["Success"] = "Правило добавлено. Оно сразу учитывается при назначении экспертов.";
    }, nameof(Conflicts));

    [Authorize(Roles = Roles.OrgAdmin)]
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> DeleteConflict(Guid ruleId) => Run(async () =>
    {
        var rule = await admin.DeleteConflictRuleAsync(ruleId);
        await audit.RecordAsync("Admin.ConflictRuleDelete", "ConflictOfInterestRule", rule.Id.ToString(), rule.Reason);
        TempData["Success"] = "Правило удалено.";
    }, nameof(Conflicts));

    // ================= Организации (Палата) =================

    [Authorize(Roles = Roles.SystemAdmin)]
    public async Task<IActionResult> Organizations()
    {
        try
        {
            return View(await admin.ListOrganizationsAsync());
        }
        catch (DomainException)
        {
            return Forbid();
        }
    }

    [Authorize(Roles = Roles.SystemAdmin)]
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> CreateOrganization(string? name, string? bin, OrganizationType type,
        string? adminFullName, string? adminEmail) => Run(async () =>
    {
        var (org, account) = await admin.CreateOrganizationAsync(name ?? "", bin ?? "", type, adminFullName ?? "", adminEmail ?? "");
        await audit.RecordAsync("Admin.OrganizationCreate", nameof(Organization), org.Id.ToString(),
            $"{org.Name}, БИН {org.Bin}, {type}; первый пользователь {account.Email}");
        ShowTemporaryPassword(account, $"Организация {org.Name} зарегистрирована.");
    }, nameof(Organizations));

    [Authorize(Roles = Roles.SystemAdmin)]
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> AddOrganizationUser(Guid organizationId, string? fullName, string? email) => Run(async () =>
    {
        var account = await admin.AddOrganizationUserAsync(organizationId, fullName ?? "", email ?? "");
        await audit.RecordAsync("Admin.UserCreate", "User", account.UserId.ToString(),
            $"{account.Email}; организация {organizationId}");
        ShowTemporaryPassword(account, "Пользователь добавлен.");
    }, nameof(Organizations));

    // ================= Вспомогательное =================

    private async Task<IActionResult> Run(Func<Task> action, string redirectTo)
    {
        try
        {
            await action();
        }
        catch (DomainException ex)
        {
            TempData["Error"] = ex.Message;
        }
        return RedirectToAction(redirectTo);
    }

    /// <summary>
    /// Временный пароль показывается администратору один раз (TempData живёт до следующего показа)
    /// и нигде не сохраняется: ни в базе в открытом виде, ни в журнале аудита.
    /// </summary>
    private void ShowTemporaryPassword(Infrastructure.Admin.CreatedAccount account, string message)
    {
        TempData["Success"] = message;
        TempData["TempAccountName"] = account.FullName;
        TempData["TempAccountEmail"] = account.Email;
        TempData["TempAccountPassword"] = account.TemporaryPassword;
    }
}
