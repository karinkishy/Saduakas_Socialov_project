using Microsoft.AspNetCore.Identity;

namespace Expertise.Infrastructure.Identity;

/// <summary>Сообщения ASP.NET Core Identity на русском — пользователь видит их на экране.</summary>
public class RussianIdentityErrorDescriber : IdentityErrorDescriber
{
    private static IdentityError E(string code, string text) => new() { Code = code, Description = text };

    public override IdentityError DuplicateEmail(string email) => E(nameof(DuplicateEmail), $"E-mail {email} уже используется.");
    public override IdentityError DuplicateUserName(string userName) => E(nameof(DuplicateUserName), $"Пользователь {userName} уже существует.");
    public override IdentityError InvalidEmail(string? email) => E(nameof(InvalidEmail), $"Некорректный e-mail: {email}.");
    public override IdentityError InvalidUserName(string? userName) => E(nameof(InvalidUserName), $"Недопустимые символы в имени пользователя: {userName}.");
    public override IdentityError PasswordMismatch() => E(nameof(PasswordMismatch), "Неверный текущий пароль.");
    public override IdentityError PasswordTooShort(int length) => E(nameof(PasswordTooShort), $"Пароль должен быть не короче {length} символов.");
    public override IdentityError PasswordRequiresDigit() => E(nameof(PasswordRequiresDigit), "Пароль должен содержать цифру.");
    public override IdentityError PasswordRequiresLower() => E(nameof(PasswordRequiresLower), "Пароль должен содержать строчную латинскую букву.");
    public override IdentityError PasswordRequiresUpper() => E(nameof(PasswordRequiresUpper), "Пароль должен содержать заглавную латинскую букву.");
    public override IdentityError PasswordRequiresNonAlphanumeric() => E(nameof(PasswordRequiresNonAlphanumeric), "Пароль должен содержать спецсимвол (например, ! или #).");
    public override IdentityError PasswordRequiresUniqueChars(int uniqueChars) => E(nameof(PasswordRequiresUniqueChars), $"В пароле должно быть не меньше {uniqueChars} разных символов.");
    public override IdentityError UserAlreadyInRole(string role) => E(nameof(UserAlreadyInRole), $"У пользователя уже есть роль {role}.");
    public override IdentityError DefaultError() => E(nameof(DefaultError), "Не удалось выполнить операцию.");
}
