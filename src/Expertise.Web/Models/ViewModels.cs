using System.ComponentModel.DataAnnotations;
using Expertise.Domain.Projects;
using Microsoft.AspNetCore.Mvc.Rendering;

namespace Expertise.Web.Models;

public class LoginViewModel
{
    [Required(ErrorMessage = "Введите e-mail")]
    [EmailAddress(ErrorMessage = "Некорректный e-mail")]
    [Display(Name = "E-mail")]
    public string Email { get; set; } = "";

    [Required(ErrorMessage = "Введите пароль")]
    [DataType(DataType.Password)]
    [Display(Name = "Пароль")]
    public string Password { get; set; } = "";

    public string? ReturnUrl { get; set; }
}

public class ProjectCreateViewModel
{
    [Required(ErrorMessage = "Укажите наименование объекта")]
    [StringLength(500)]
    [Display(Name = "Наименование объекта")]
    public string Name { get; set; } = "";

    [Required(ErrorMessage = "Укажите местоположение")]
    [StringLength(500)]
    [Display(Name = "Местоположение (адрес)")]
    public string ObjectAddress { get; set; } = "";

    [StringLength(300)]
    [Display(Name = "Проектировщик")]
    public string? DesignerName { get; set; }

    [Display(Name = "Стадия")]
    public ProjectStage Stage { get; set; } = ProjectStage.WorkingDesign;

    [Display(Name = "Вид экспертизы")]
    public ExpertiseType ExpertiseType { get; set; }

    [Required(ErrorMessage = "Выберите экспертную организацию")]
    [Display(Name = "Экспертная организация")]
    public Guid? ExpertOrganizationId { get; set; }

    public List<SelectListItem> ExpertOrganizations { get; set; } = [];
}

public record DashboardViewModel(
    string FullName,
    string OrganizationName,
    IReadOnlyList<string> Roles,
    IReadOnlyDictionary<ProjectStatus, int> ProjectsByStatus);

public class ChangePasswordViewModel
{
    [Required(ErrorMessage = "Введите текущий пароль")]
    [DataType(DataType.Password)]
    [Display(Name = "Текущий пароль")]
    public string CurrentPassword { get; set; } = "";

    [Required(ErrorMessage = "Введите новый пароль")]
    [DataType(DataType.Password)]
    [Display(Name = "Новый пароль")]
    public string NewPassword { get; set; } = "";

    [Required(ErrorMessage = "Повторите новый пароль")]
    [DataType(DataType.Password)]
    [Compare(nameof(NewPassword), ErrorMessage = "Пароли не совпадают")]
    [Display(Name = "Новый пароль ещё раз")]
    public string ConfirmPassword { get; set; } = "";

    /// <summary>Пароль временный — пользователь не может пропустить смену.</summary>
    public bool IsForced { get; set; }
}

public class RegisterConfirmViewModel
{
    /// <summary>Защищённые данные проверенного сертификата (живут 15 минут).</summary>
    public string Ticket { get; set; } = "";

    [Required(ErrorMessage = "Укажите e-mail")]
    [EmailAddress(ErrorMessage = "Некорректный e-mail")]
    [Display(Name = "E-mail (логин)")]
    public string Email { get; set; } = "";

    [Required(ErrorMessage = "Придумайте пароль")]
    [DataType(DataType.Password)]
    [Display(Name = "Пароль")]
    public string Password { get; set; } = "";

    [Required(ErrorMessage = "Повторите пароль")]
    [DataType(DataType.Password)]
    [Compare(nameof(Password), ErrorMessage = "Пароли не совпадают")]
    [Display(Name = "Пароль ещё раз")]
    public string ConfirmPassword { get; set; } = "";

    [Microsoft.AspNetCore.Mvc.ModelBinding.Validation.ValidateNever]
    public Expertise.Infrastructure.Eds.EdsIdentity Identity { get; set; } = null!;

    [Microsoft.AspNetCore.Mvc.ModelBinding.Validation.ValidateNever]
    public Expertise.Infrastructure.Eds.EdsRegistrationPlan Plan { get; set; } = null!;
}
