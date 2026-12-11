using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Security.Claims;
using Expertise.Domain.Common;
using Expertise.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;

namespace Expertise.Web.Security;

/// <summary>Текущий пользователь из cookie авторизации.</summary>
public class HttpCurrentUser(IHttpContextAccessor accessor) : ICurrentUser
{
    private ClaimsPrincipal? Principal => accessor.HttpContext?.User;

    public Guid? UserId =>
        Guid.TryParse(Principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    public Guid? OrganizationId =>
        Guid.TryParse(Principal?.FindFirstValue(AppClaims.OrganizationId), out var id) ? id : null;

    public string? UserName =>
        Principal?.FindFirstValue(AppClaims.FullName) ?? Principal?.Identity?.Name;

    public bool IsInRole(string role) => Principal?.IsInRole(role) ?? false;
}

/// <summary>При входе добавляет в cookie организацию и ФИО пользователя.</summary>
public class AppClaimsPrincipalFactory(
    UserManager<AppUser> userManager,
    RoleManager<AppRole> roleManager,
    IOptions<IdentityOptions> options)
    : UserClaimsPrincipalFactory<AppUser, AppRole>(userManager, roleManager, options)
{
    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(AppUser user)
    {
        var identity = await base.GenerateClaimsAsync(user);
        identity.AddClaim(new Claim(AppClaims.OrganizationId, user.OrganizationId.ToString()));
        identity.AddClaim(new Claim(AppClaims.FullName, user.FullName));
        if (user.MustChangePassword)
            identity.AddClaim(new Claim(AppClaims.MustChangePassword, "1"));
        return identity;
    }
}

public static class DisplayExtensions
{
    /// <summary>Русское название значения enum из атрибута [Display].</summary>
    public static string DisplayName(this Enum value) =>
        value.GetType().GetField(value.ToString())?.GetCustomAttribute<DisplayAttribute>()?.Name
        ?? value.ToString();
}

/// <summary>
/// Временный пароль, выданный администратором, нужно сменить при первом входе.
/// До этого доступны только смена пароля, выход и справка.
/// </summary>
public class MustChangePasswordFilter : IAsyncActionFilter
{
    private static readonly HashSet<string> Allowed =
        ["Account.ChangePassword", "Account.Logout", "Account.Login", "Account.LoginEds", "Account.EdsChallenge", "Help.Index"];

    public Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var user = context.HttpContext.User;
        var route = context.RouteData.Values;
        var action = $"{route["controller"]}.{route["action"]}";

        if (user.Identity?.IsAuthenticated == true && user.HasClaim(AppClaims.MustChangePassword, "1") && !Allowed.Contains(action))
        {
            context.Result = new RedirectToActionResult("ChangePassword", "Account", null);
            return Task.CompletedTask;
        }
        return next();
    }
}
