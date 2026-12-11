using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Expertise.Web.Controllers;

/// <summary>
/// Справка — руководство пользователя внутри системы. Доступна без входа, чтобы ссылку
/// можно было дать со страницы входа; служебных данных на странице нет.
/// </summary>
[AllowAnonymous]
public class HelpController : Controller
{
    public IActionResult Index() => View();
}
