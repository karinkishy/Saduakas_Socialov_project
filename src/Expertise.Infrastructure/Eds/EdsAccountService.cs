using Expertise.Domain.Common;
using Expertise.Domain.Organizations;
using Expertise.Infrastructure.Identity;
using Expertise.Infrastructure.Notifications;
using Expertise.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Expertise.Infrastructure.Eds;

public enum EdsRegistrationKind
{
    /// <summary>БИН в системе нет — регистрируется новая организация-заказчик.</summary>
    NewCustomerOrganization,
    /// <summary>Сотрудник зарегистрированного заказчика — учётная запись активна сразу.</summary>
    JoinCustomer,
    /// <summary>Сотрудник экспертной организации или Палаты — роли назначит администратор.</summary>
    JoinWithApproval,
    AlreadyRegistered,
    NotLegalEntity
}

public record EdsRegistrationPlan(EdsRegistrationKind Kind, Organization? Organization)
{
    public bool CanRegister => Kind is not (EdsRegistrationKind.AlreadyRegistered or EdsRegistrationKind.NotLegalEntity);

    public string Description => Kind switch
    {
        EdsRegistrationKind.NewCustomerOrganization =>
            "Организации с этим БИН ещё нет в системе. Она будет зарегистрирована как заказчик, а вы — её первым пользователем.",
        EdsRegistrationKind.JoinCustomer =>
            $"Вы будете добавлены в организацию {Organization!.Name} с ролью заказчика и сразу сможете подавать проекты.",
        EdsRegistrationKind.JoinWithApproval =>
            $"Организация {Organization!.Name} уже работает в системе. Заявка уйдёт её администратору — он назначит вам роли.",
        EdsRegistrationKind.AlreadyRegistered =>
            "Вы уже зарегистрированы в этой организации. Войдите с помощью ЭЦП.",
        _ => "Регистрация доступна только по ключу сотрудника юридического лица (в сертификате должен быть БИН). " +
             "Ключ физического лица не подходит."
    };
}

public record EdsRegistrationResult(AppUser User, EdsRegistrationPlan Plan)
{
    public bool PendingApproval => User.PendingApproval;
}

/// <summary>Регистрация, вход и привязка учётной записи по ключу ЭЦП.</summary>
public class EdsAccountService(AppDbContext db, UserManager<AppUser> users, Notifier notify, TimeProvider clock)
{
    public async Task<EdsRegistrationPlan> PlanAsync(EdsIdentity identity, CancellationToken ct = default)
    {
        if (!identity.IsLegalEntity)
            return new EdsRegistrationPlan(EdsRegistrationKind.NotLegalEntity, null);

        var org = await db.Organizations.FirstOrDefaultAsync(o => o.Bin == identity.Bin, ct);
        if (org is null)
            return new EdsRegistrationPlan(EdsRegistrationKind.NewCustomerOrganization, null);
        if (await db.Users.AnyAsync(u => u.OrganizationId == org.Id && u.Iin == identity.Iin, ct))
            return new EdsRegistrationPlan(EdsRegistrationKind.AlreadyRegistered, org);
        return new EdsRegistrationPlan(
            org.Type == OrganizationType.Customer ? EdsRegistrationKind.JoinCustomer : EdsRegistrationKind.JoinWithApproval, org);
    }

    /// <summary>
    /// Создаёт учётную запись по проверенным данным сертификата. ФИО, ИИН и организация берутся
    /// только из сертификата — пользователь вводит лишь e-mail и пароль. Изменения уведомлений
    /// сохраняет вызывающий (вместе с записью аудита).
    /// </summary>
    public async Task<EdsRegistrationResult> RegisterAsync(EdsIdentity identity, string email, string password,
        CancellationToken ct = default)
    {
        var plan = await PlanAsync(identity, ct);
        if (!plan.CanRegister)
            throw new DomainException(plan.Description);

        var org = plan.Organization;
        var createdOrg = false;
        if (org is null)
        {
            org = new Organization
            {
                Name = string.IsNullOrWhiteSpace(identity.OrganizationName) ? $"Организация БИН {identity.Bin}" : identity.OrganizationName,
                Bin = identity.Bin!,
                Type = OrganizationType.Customer,
                CreatedAt = clock.GetUtcNow().UtcDateTime
            };
            db.Organizations.Add(org);
            await db.SaveChangesAsync(ct);
            createdOrg = true;
        }

        var pending = plan.Kind == EdsRegistrationKind.JoinWithApproval;
        var user = new AppUser
        {
            FullName = identity.FullName,
            Email = email.Trim(),
            UserName = email.Trim(),
            EmailConfirmed = true,
            OrganizationId = org.Id,
            Iin = identity.Iin,
            PendingApproval = pending,
            RegisteredAt = clock.GetUtcNow().UtcDateTime,
            LockoutEnabled = true
        };

        try
        {
            Check(await users.CreateAsync(user, password));
            if (!pending)
                Check(await users.AddToRoleAsync(user, Roles.Customer));
        }
        catch
        {
            if (createdOrg)
            {
                db.Organizations.Remove(org);
                await db.SaveChangesAsync(ct);
            }
            throw;
        }

        if (pending)
        {
            var adminRole = org.Type == OrganizationType.Chamber ? Roles.SystemAdmin : Roles.OrgAdmin;
            await notify.ToRolesAsync(org.Id, [adminRole], "Заявка на регистрацию по ЭЦП",
                $"{user.FullName} (ИИН {identity.MaskedIin}) зарегистрировался по ключу ЭЦП вашей организации. Назначьте роли или отклоните заявку.",
                "/Admin#requests", ct);
        }
        return new EdsRegistrationResult(user, plan);
    }

    /// <summary>Пользователь для входа: организация — по БИН из сертификата, сотрудник — по ИИН.</summary>
    public async Task<AppUser?> FindForLoginAsync(EdsIdentity identity, CancellationToken ct = default)
    {
        if (!identity.IsLegalEntity)
            return null;
        return await (from u in db.Users
                      join o in db.Organizations on u.OrganizationId equals o.Id
                      where o.Bin == identity.Bin && u.Iin == identity.Iin
                      select u).FirstOrDefaultAsync(ct);
    }

    /// <summary>Привязать ключ к уже существующей учётной записи (например, созданной администратором).</summary>
    public async Task BindAsync(AppUser user, EdsIdentity identity, CancellationToken ct = default)
    {
        var org = await db.Organizations.FirstAsync(o => o.Id == user.OrganizationId, ct);
        if (identity.Bin != org.Bin)
            throw new DomainException(identity.IsLegalEntity
                ? $"Ключ выдан сотруднику другой организации (БИН {identity.Bin}), а вы работаете в {org.Name} (БИН {org.Bin})."
                : "Нужен ключ сотрудника вашей организации (в сертификате должен быть БИН).");
        if (await db.Users.AnyAsync(u => u.OrganizationId == org.Id && u.Iin == identity.Iin && u.Id != user.Id, ct))
            throw new DomainException("Этот ключ уже привязан к другой учётной записи вашей организации.");

        user.Iin = identity.Iin;
        Check(await users.UpdateAsync(user));
    }

    public async Task UnbindAsync(AppUser user)
    {
        user.Iin = null;
        Check(await users.UpdateAsync(user));
    }

    private static void Check(IdentityResult result)
    {
        if (!result.Succeeded)
            throw new DomainException(string.Join(" ", result.Errors.Select(e => e.Description)));
    }
}
