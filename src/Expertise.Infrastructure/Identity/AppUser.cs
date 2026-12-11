using Expertise.Domain.Organizations;
using Microsoft.AspNetCore.Identity;

namespace Expertise.Infrastructure.Identity;

/// <summary>Учётная запись пользователя. Каждый пользователь принадлежит ровно одной организации.</summary>
public class AppUser : IdentityUser<Guid>
{
    public required string FullName { get; set; }
    public Guid OrganizationId { get; set; }
    public Organization? Organization { get; set; }

    /// <summary>Пароль выдан администратором (временный) — при входе пользователь обязан его сменить.</summary>
    public bool MustChangePassword { get; set; }

    /// <summary>ИИН владельца привязанного ключа ЭЦП — по нему выполняется вход через NCALayer.</summary>
    public string? Iin { get; set; }

    /// <summary>Зарегистрировался сам по ЭЦП и ждёт, пока администратор организации назначит роли.</summary>
    public bool PendingApproval { get; set; }

    /// <summary>Когда учётная запись создана самостоятельной регистрацией.</summary>
    public DateTime? RegisteredAt { get; set; }
}

public class AppRole : IdentityRole<Guid>
{
    public AppRole() { }
    public AppRole(string name) : base(name) { }
}

/// <summary>Дополнительные claims, которые кладутся в cookie при входе.</summary>
public static class AppClaims
{
    public const string OrganizationId = "org_id";
    public const string FullName = "full_name";
    public const string MustChangePassword = "must_change_pw";
}
