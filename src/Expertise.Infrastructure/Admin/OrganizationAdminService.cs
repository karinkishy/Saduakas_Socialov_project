using System.Security.Cryptography;
using Expertise.Domain.Cases;
using Expertise.Domain.Common;
using Expertise.Domain.Organizations;
using Expertise.Infrastructure.Identity;
using Expertise.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Expertise.Infrastructure.Admin;

public record StaffMember(Guid Id, string FullName, string Email, IReadOnlyList<string> Roles,
    bool IsBlocked, bool IsTemporarilyLocked, bool MustChangePassword, bool IsCurrentUser);

/// <summary>Учётная запись, созданная администратором. Временный пароль показывается один раз.</summary>
public record CreatedAccount(Guid UserId, string FullName, string Email, string TemporaryPassword);

public record ConflictRuleRow(Guid Id, string ExpertName, string CustomerName, string Reason, bool IsBlocking, DateTime CreatedAt);

public record OrganizationRow(Guid Id, string Name, string Bin, OrganizationType Type, int Users, int ActiveUsers, DateTime CreatedAt);

public record Option(Guid Id, string Name);

/// <summary>Заявка сотрудника, зарегистрировавшегося по ЭЦП.</summary>
public record RegistrationRequest(Guid Id, string FullName, string Email, string? Iin, DateTime? RegisteredAt);

/// <summary>
/// Администрирование: сотрудники и роли своей организации, правила конфликта интересов,
/// реестр организаций для Палаты. Все проверки прав — здесь, а не только в контроллере.
/// </summary>
public class OrganizationAdminService(
    AppDbContext db,
    UserManager<AppUser> users,
    ICurrentUser currentUser,
    TimeProvider clock)
{
    /// <summary>Блокировка администратором отличается от временной (после неверных паролей) сроком.</summary>
    private static readonly DateTimeOffset BlockedForever = new(9999, 12, 31, 0, 0, 0, TimeSpan.Zero);

    public static IReadOnlyList<string> AssignableRoles(OrganizationType type) => type switch
    {
        OrganizationType.ExpertOrganization => [Roles.OrgAdmin, Roles.GroupLead, Roles.Expert, Roles.Signer, Roles.Auditor],
        OrganizationType.Customer => [Roles.Customer],
        OrganizationType.Chamber => [Roles.SystemAdmin, Roles.Support, Roles.Auditor],
        _ => []
    };

    /// <summary>Роль, с которой создаётся первый пользователь новой организации.</summary>
    public static string PrimaryRole(OrganizationType type) => type switch
    {
        OrganizationType.ExpertOrganization => Roles.OrgAdmin,
        OrganizationType.Customer => Roles.Customer,
        _ => throw new DomainException("Для этого типа организации нельзя создать пользователя отсюда.")
    };

    private static string AdminRoleOf(OrganizationType type) =>
        type == OrganizationType.Chamber ? Roles.SystemAdmin : Roles.OrgAdmin;

    // ================= Сотрудники своей организации =================

    public async Task<Organization> CurrentOrganizationAsync(CancellationToken ct = default)
    {
        if (!currentUser.IsInRole(Roles.OrgAdmin) && !currentUser.IsInRole(Roles.SystemAdmin))
            throw new DomainException("Администрирование доступно только администраторам.");
        var orgId = currentUser.OrganizationId ?? throw new DomainException("Не определена организация.");
        return await db.Organizations.FirstAsync(o => o.Id == orgId, ct);
    }

    public async Task<List<StaffMember>> ListStaffAsync(CancellationToken ct = default)
    {
        var org = await CurrentOrganizationAsync(ct);
        return await StaffOfAsync(org.Id, ct);
    }

    private async Task<List<StaffMember>> StaffOfAsync(Guid orgId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var people = await db.Users.Where(u => u.OrganizationId == orgId && !u.PendingApproval)
            .OrderBy(u => u.FullName).ToListAsync(ct);
        var ids = people.Select(u => u.Id).ToList();
        var roles = await (from ur in db.UserRoles
                           join r in db.Roles on ur.RoleId equals r.Id
                           where ids.Contains(ur.UserId)
                           select new { ur.UserId, r.Name }).ToListAsync(ct);

        return people.Select(u => new StaffMember(
            u.Id, u.FullName, u.Email ?? "",
            roles.Where(r => r.UserId == u.Id).Select(r => r.Name!).OrderBy(r => r).ToList(),
            IsBlocked(u),
            !IsBlocked(u) && u.LockoutEnd > now,
            u.MustChangePassword,
            u.Id == currentUser.UserId)).ToList();
    }

    public async Task<CreatedAccount> CreateUserAsync(string fullName, string email, IReadOnlyCollection<string> roles,
        CancellationToken ct = default)
    {
        var org = await CurrentOrganizationAsync(ct);
        EnsureRolesAllowed(org.Type, roles);
        return await CreateAccountAsync(org.Id, fullName, email, roles);
    }

    public async Task SetRolesAsync(Guid userId, IReadOnlyCollection<string> roles, CancellationToken ct = default)
    {
        var org = await CurrentOrganizationAsync(ct);
        var user = await FindStaffAsync(org.Id, userId, ct);
        EnsureRolesAllowed(org.Type, roles);

        var adminRole = AdminRoleOf(org.Type);
        var current = await users.GetRolesAsync(user);
        if (current.Contains(adminRole) && !roles.Contains(adminRole))
        {
            if (user.Id == currentUser.UserId)
                throw new DomainException("Нельзя снять роль администратора с самого себя.");
            await EnsureAnotherActiveAdminAsync(org, user.Id, ct);
        }

        Check(await users.RemoveFromRolesAsync(user, current.Except(roles)));
        Check(await users.AddToRolesAsync(user, roles.Except(current)));
        // Новая метка безопасности — сеанс пользователя обновит роли в течение минуты.
        Check(await users.UpdateSecurityStampAsync(user));
    }

    public async Task SetBlockedAsync(Guid userId, bool blocked, CancellationToken ct = default)
    {
        var org = await CurrentOrganizationAsync(ct);
        var user = await FindStaffAsync(org.Id, userId, ct);

        if (blocked)
        {
            if (user.Id == currentUser.UserId)
                throw new DomainException("Нельзя заблокировать самого себя.");
            if ((await users.GetRolesAsync(user)).Contains(AdminRoleOf(org.Type)))
                await EnsureAnotherActiveAdminAsync(org, user.Id, ct);

            Check(await users.SetLockoutEnabledAsync(user, true));
            Check(await users.SetLockoutEndDateAsync(user, BlockedForever));
            Check(await users.UpdateSecurityStampAsync(user)); // завершить открытые сеансы
        }
        else
        {
            Check(await users.SetLockoutEndDateAsync(user, null));
            Check(await users.ResetAccessFailedCountAsync(user));
        }
    }

    public async Task<CreatedAccount> ResetPasswordAsync(Guid userId, CancellationToken ct = default)
    {
        var org = await CurrentOrganizationAsync(ct);
        var user = await FindStaffAsync(org.Id, userId, ct);
        if (user.Id == currentUser.UserId)
            throw new DomainException("Свой пароль меняйте на странице «Сменить пароль».");

        var temporary = GenerateTemporaryPassword();
        Check(await users.RemovePasswordAsync(user));
        Check(await users.AddPasswordAsync(user, temporary));
        user.MustChangePassword = true;
        Check(await users.UpdateAsync(user));
        Check(await users.UpdateSecurityStampAsync(user));
        return new CreatedAccount(user.Id, user.FullName, user.Email ?? "", temporary);
    }

    // ================= Заявки на регистрацию по ЭЦП =================

    public async Task<List<RegistrationRequest>> ListRegistrationRequestsAsync(CancellationToken ct = default)
    {
        var org = await CurrentOrganizationAsync(ct);
        return await db.Users.Where(u => u.OrganizationId == org.Id && u.PendingApproval)
            .OrderBy(u => u.RegisteredAt)
            .Select(u => new RegistrationRequest(u.Id, u.FullName, u.Email ?? "", u.Iin, u.RegisteredAt))
            .ToListAsync(ct);
    }

    public async Task<AppUser> ApproveRegistrationAsync(Guid userId, IReadOnlyCollection<string> roles, CancellationToken ct = default)
    {
        var org = await CurrentOrganizationAsync(ct);
        var user = await FindRequestAsync(org.Id, userId, ct);
        EnsureRolesAllowed(org.Type, roles);

        Check(await users.AddToRolesAsync(user, roles));
        user.PendingApproval = false;
        Check(await users.UpdateAsync(user));
        Check(await users.UpdateSecurityStampAsync(user));
        return user;
    }

    public async Task<AppUser> RejectRegistrationAsync(Guid userId, CancellationToken ct = default)
    {
        var org = await CurrentOrganizationAsync(ct);
        var user = await FindRequestAsync(org.Id, userId, ct);
        Check(await users.DeleteAsync(user));
        return user;
    }

    private async Task<AppUser> FindRequestAsync(Guid orgId, Guid userId, CancellationToken ct) =>
        await db.Users.FirstOrDefaultAsync(u => u.Id == userId && u.OrganizationId == orgId && u.PendingApproval, ct)
        ?? throw new DomainException("Заявка не найдена — возможно, её уже рассмотрели.");

    // ================= Конфликт интересов =================

    public async Task<List<ConflictRuleRow>> ListConflictRulesAsync(CancellationToken ct = default)
    {
        var experts = await ExpertsAsync(ct);
        var ids = experts.Select(e => e.Id).ToList();
        var rules = await db.ConflictOfInterestRules.Where(r => ids.Contains(r.ExpertUserId))
            .OrderBy(r => r.CreatedAt).ToListAsync(ct);
        var customers = (await CustomersAsync(ct)).ToDictionary(c => c.Id, c => c.Name);

        return rules.Select(r => new ConflictRuleRow(r.Id,
            experts.First(e => e.Id == r.ExpertUserId).Name,
            customers.GetValueOrDefault(r.CustomerOrganizationId, "—"),
            r.Reason, r.IsBlocking, r.CreatedAt)).ToList();
    }

    /// <summary>Эксперты своей организации — правила можно вести только для них.</summary>
    public async Task<List<Option>> ExpertsAsync(CancellationToken ct = default)
    {
        var org = await ExpertOrganizationAsync(ct);
        return await (from u in db.Users
                      join ur in db.UserRoles on u.Id equals ur.UserId
                      join r in db.Roles on ur.RoleId equals r.Id
                      where u.OrganizationId == org.Id && r.Name == Roles.Expert
                      orderby u.FullName
                      select new Option(u.Id, u.FullName)).Distinct().ToListAsync(ct);
    }

    public Task<List<Option>> CustomersAsync(CancellationToken ct = default) =>
        db.Organizations.Where(o => o.Type == OrganizationType.Customer).OrderBy(o => o.Name)
            .Select(o => new Option(o.Id, o.Name)).ToListAsync(ct);

    public async Task<ConflictOfInterestRule> AddConflictRuleAsync(Guid expertUserId, Guid customerOrganizationId,
        string reason, bool isBlocking, CancellationToken ct = default)
    {
        if ((await ExpertsAsync(ct)).All(e => e.Id != expertUserId))
            throw new DomainException("Выберите эксперта своей организации.");
        if ((await CustomersAsync(ct)).All(c => c.Id != customerOrganizationId))
            throw new DomainException("Выберите организацию-заказчика.");
        if (string.IsNullOrWhiteSpace(reason))
            throw new DomainException("Укажите основание конфликта интересов.");
        if (await db.ConflictOfInterestRules.AnyAsync(r =>
                r.ExpertUserId == expertUserId && r.CustomerOrganizationId == customerOrganizationId, ct))
            throw new DomainException("Для этой пары эксперт — заказчик правило уже есть.");

        var rule = new ConflictOfInterestRule
        {
            ExpertUserId = expertUserId,
            CustomerOrganizationId = customerOrganizationId,
            Reason = reason.Trim(),
            IsBlocking = isBlocking,
            CreatedAt = clock.GetUtcNow().UtcDateTime
        };
        db.ConflictOfInterestRules.Add(rule);
        return rule;
    }

    public async Task<ConflictOfInterestRule> DeleteConflictRuleAsync(Guid ruleId, CancellationToken ct = default)
    {
        var ids = (await ExpertsAsync(ct)).Select(e => e.Id).ToList();
        var rule = await db.ConflictOfInterestRules.FirstOrDefaultAsync(r => r.Id == ruleId && ids.Contains(r.ExpertUserId), ct)
                   ?? throw new DomainException("Правило не найдено.");
        db.ConflictOfInterestRules.Remove(rule);
        return rule;
    }

    private async Task<Organization> ExpertOrganizationAsync(CancellationToken ct)
    {
        var org = await CurrentOrganizationAsync(ct);
        if (org.Type != OrganizationType.ExpertOrganization || !currentUser.IsInRole(Roles.OrgAdmin))
            throw new DomainException("Правила конфликта интересов ведёт администратор экспертной организации.");
        return org;
    }

    // ================= Организации (Палата) =================

    public async Task<List<OrganizationRow>> ListOrganizationsAsync(CancellationToken ct = default)
    {
        await ChamberAsync(ct);
        var threshold = clock.GetUtcNow().AddYears(50);
        var counts = await db.Users.GroupBy(u => u.OrganizationId)
            .Select(g => new { g.Key, All = g.Count(), Active = g.Count(u => u.LockoutEnd == null || u.LockoutEnd < threshold) })
            .ToDictionaryAsync(x => x.Key, ct);

        return (await db.Organizations.OrderBy(o => o.Type).ThenBy(o => o.Name).ToListAsync(ct))
            .Select(o => new OrganizationRow(o.Id, o.Name, o.Bin, o.Type,
                counts.GetValueOrDefault(o.Id)?.All ?? 0, counts.GetValueOrDefault(o.Id)?.Active ?? 0, o.CreatedAt))
            .ToList();
    }

    public async Task<(Organization Organization, CreatedAccount Admin)> CreateOrganizationAsync(
        string name, string bin, OrganizationType type, string adminFullName, string adminEmail, CancellationToken ct = default)
    {
        await ChamberAsync(ct);
        if (type is not (OrganizationType.ExpertOrganization or OrganizationType.Customer))
            throw new DomainException("Можно создать экспертную организацию или организацию-заказчика.");
        if (string.IsNullOrWhiteSpace(name))
            throw new DomainException("Укажите наименование организации.");
        bin = bin.Trim();
        if (bin.Length != 12 || !bin.All(char.IsAsciiDigit))
            throw new DomainException("БИН должен состоять из 12 цифр.");
        if (await db.Organizations.AnyAsync(o => o.Bin == bin, ct))
            throw new DomainException("Организация с таким БИН уже зарегистрирована.");

        var org = new Organization { Name = name.Trim(), Bin = bin, Type = type, CreatedAt = clock.GetUtcNow().UtcDateTime };
        db.Organizations.Add(org);
        await db.SaveChangesAsync(ct);

        try
        {
            return (org, await CreateAccountAsync(org.Id, adminFullName, adminEmail, [PrimaryRole(type)]));
        }
        catch
        {
            // Пользователя создать не удалось (например, e-mail занят) — не оставляем пустую организацию.
            db.Organizations.Remove(org);
            await db.SaveChangesAsync(ct);
            throw;
        }
    }

    /// <summary>Палата добавляет пользователя в организацию-участника (администратора или сотрудника заказчика).</summary>
    public async Task<CreatedAccount> AddOrganizationUserAsync(Guid organizationId, string fullName, string email,
        CancellationToken ct = default)
    {
        await ChamberAsync(ct);
        var org = await db.Organizations.FirstOrDefaultAsync(o => o.Id == organizationId, ct)
                  ?? throw new DomainException("Организация не найдена.");
        return await CreateAccountAsync(org.Id, fullName, email, [PrimaryRole(org.Type)]);
    }

    private async Task ChamberAsync(CancellationToken ct)
    {
        var org = await CurrentOrganizationAsync(ct);
        if (org.Type != OrganizationType.Chamber || !currentUser.IsInRole(Roles.SystemAdmin))
            throw new DomainException("Реестр организаций ведёт администратор Палаты.");
    }

    // ================= Вспомогательное =================

    private async Task<CreatedAccount> CreateAccountAsync(Guid orgId, string fullName, string email,
        IReadOnlyCollection<string> roles)
    {
        if (string.IsNullOrWhiteSpace(fullName))
            throw new DomainException("Укажите ФИО.");
        email = email.Trim();

        var user = new AppUser
        {
            FullName = fullName.Trim(),
            Email = email,
            UserName = email,
            EmailConfirmed = true,
            OrganizationId = orgId,
            MustChangePassword = true,
            LockoutEnabled = true
        };
        var temporary = GenerateTemporaryPassword();
        Check(await users.CreateAsync(user, temporary));
        Check(await users.AddToRolesAsync(user, roles));
        return new CreatedAccount(user.Id, user.FullName, email, temporary);
    }

    private async Task<AppUser> FindStaffAsync(Guid orgId, Guid userId, CancellationToken ct) =>
        await db.Users.FirstOrDefaultAsync(u => u.Id == userId && u.OrganizationId == orgId, ct)
        ?? throw new DomainException("Сотрудник не найден в вашей организации.");

    private static void EnsureRolesAllowed(OrganizationType type, IReadOnlyCollection<string> roles)
    {
        if (roles.Count == 0)
            throw new DomainException("Выберите хотя бы одну роль.");
        var allowed = AssignableRoles(type);
        var wrong = roles.Where(r => !allowed.Contains(r)).ToList();
        if (wrong.Count > 0)
            throw new DomainException($"Роль «{string.Join(", ", wrong.Select(Roles.DisplayName))}» недоступна для организации этого типа.");
    }

    /// <summary>В организации всегда должен остаться хотя бы один действующий администратор.</summary>
    private async Task EnsureAnotherActiveAdminAsync(Organization org, Guid exceptUserId, CancellationToken ct)
    {
        var role = AdminRoleOf(org.Type);
        var others = (await StaffOfAsync(org.Id, ct))
            .Count(s => s.Id != exceptUserId && !s.IsBlocked && s.Roles.Contains(role));
        if (others == 0)
            throw new DomainException("Это последний действующий администратор организации — сначала назначьте другого.");
    }

    private bool IsBlocked(AppUser u) => u.LockoutEnd > clock.GetUtcNow().AddYears(50);

    private static void Check(IdentityResult result)
    {
        if (!result.Succeeded)
            throw new DomainException(string.Join(" ", result.Errors.Select(e => e.Description)));
    }

    /// <summary>Временный пароль: 14 символов, есть заглавные, строчные, цифры и спецсимвол.</summary>
    public static string GenerateTemporaryPassword()
    {
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string lower = "abcdefghijkmnpqrstuvwxyz";
        const string digits = "23456789";
        const string special = "!@#$%*-_";
        const string all = upper + lower + digits + special;

        var chars = new List<char>
        {
            upper[RandomNumberGenerator.GetInt32(upper.Length)],
            lower[RandomNumberGenerator.GetInt32(lower.Length)],
            digits[RandomNumberGenerator.GetInt32(digits.Length)],
            special[RandomNumberGenerator.GetInt32(special.Length)]
        };
        while (chars.Count < 14)
            chars.Add(all[RandomNumberGenerator.GetInt32(all.Length)]);

        // Перемешиваем, чтобы обязательные символы не стояли всегда в начале.
        for (var i = chars.Count - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }
        return new string([.. chars]);
    }
}
