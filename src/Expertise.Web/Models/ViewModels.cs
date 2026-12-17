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

public record ChatMessagesViewModel(List<Expertise.Domain.Chat.ChatMessage> Messages, Guid CurrentUserId);

/// <param name="ConversationId">null — чат проекта ещё не начат, первое сообщение создаст его.</param>
public record ChatPanelViewModel(Guid? ConversationId, Guid? ProjectId, List<Expertise.Domain.Chat.ChatMessage> Messages,
    bool CanPost, Guid CurrentUserId, string EmptyText, bool ReloadAfterSend = false);

public record ProjectChatViewModel(Expertise.Domain.Projects.Project Project, ChatPanelViewModel Chat);

public record ChatListViewModel(List<Expertise.Infrastructure.Chat.ChatListRow> Projects,
    List<Expertise.Infrastructure.Chat.ChatListRow> Support);

public record SupportListViewModel(Expertise.Infrastructure.Chat.TicketScope Scope,
    List<Expertise.Infrastructure.Chat.TicketRow> Tickets, bool IsAgent);

public record SupportTicketViewModel(Expertise.Domain.Chat.Conversation Ticket, Expertise.Infrastructure.Chat.RequesterInfo? Requester,
    bool IsAgent, ChatPanelViewModel Chat);

public record ChatUnreadViewModel(int Count, bool IsAgent);

public record ContractPageViewModel(
    Expertise.Domain.Projects.Project Project,
    Expertise.Domain.Contracts.Contract? Contract,
    bool IsExecutorManager,
    bool IsCustomer,
    bool CanCreate,
    bool CanSign,
    Expertise.Domain.Contracts.ContractPartyRole? SigningParty,
    bool CanReturn);

/// <summary>Форма договора: условия и реквизиты обеих сторон.</summary>
public class ContractFormModel
{
    /// <summary>Строкой: «1 500 000,50» и «1500000.50» понимаем одинаково при любой культуре сервера.</summary>
    public string? Amount { get; set; }
    public bool VatIncluded { get; set; }
    public int PrepaymentPercent { get; set; } = 100;
    public int PaymentDays { get; set; } = 5;
    public int TermWorkingDays { get; set; } = 45;
    public string CityRu { get; set; } = "Астана";
    public string? CityKk { get; set; }
    public Expertise.Domain.Contracts.ContractParty Executor { get; set; } = new();
    public Expertise.Domain.Contracts.ContractParty Customer { get; set; } = new();

    public Expertise.Infrastructure.Contracts.ContractInput ToInput() =>
        new(ParseAmount(Amount), VatIncluded, PrepaymentPercent, PaymentDays, TermWorkingDays, CityRu, CityKk ?? "", Executor, Customer);

    private static decimal ParseAmount(string? s) =>
        decimal.TryParse((s ?? "").Replace(" ", "").Replace("\u00A0", "").Replace(',', '.'),
            System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;
}
