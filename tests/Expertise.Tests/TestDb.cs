using Expertise.Domain.Common;
using Expertise.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Expertise.Tests;

public class FakeCurrentUser(Guid? organizationId, Guid? userId = null, params string[] roles) : ICurrentUser
{
    public Guid? UserId { get; } = userId ?? Guid.NewGuid();
    public Guid? OrganizationId { get; } = organizationId;
    public string? UserName => "Тестовый пользователь";
    public bool IsInRole(string role) => roles.Contains(role);
}

/// <summary>Контекст на InMemory-БД. Одно имя базы = общие данные для разных «пользователей».</summary>
public static class TestDb
{
    public static AppDbContext Create(string databaseName, Guid? organizationId) =>
        Create(databaseName, new FakeCurrentUser(organizationId));

    public static AppDbContext Create(string databaseName, ICurrentUser user)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(databaseName)
            .Options;
        return new AppDbContext(options, user);
    }
}
