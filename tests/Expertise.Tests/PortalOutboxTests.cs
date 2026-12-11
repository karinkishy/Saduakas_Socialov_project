using Expertise.Domain.Cases;
using Expertise.Domain.Common;
using Expertise.Domain.Integration;
using Expertise.Infrastructure.Audit;
using Expertise.Infrastructure.Portal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Expertise.Tests;

/// <summary>Часы, которые двигает сам тест.</summary>
public class ManualClock(DateTime start) : TimeProvider
{
    public DateTime Now { get; private set; } = start;
    public void Advance(TimeSpan by) => Now += by;
    public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);
}

/// <summary>Портал, который отвечает по сценарию: сначала заданное число сбоев, потом квитанция.</summary>
public class ScriptedPortal(int failuresBeforeSuccess) : IPortalGateway
{
    public List<Guid> Calls { get; } = [];

    public Task<PortalSendResult> SendAsync(Guid correlationId, string messageType, string payloadJson,
        CancellationToken ct = default)
    {
        Calls.Add(correlationId);
        return Task.FromResult(Calls.Count <= failuresBeforeSuccess
            ? new PortalSendResult(false, null, "Портал ответил 503 Service Unavailable")
            : new PortalSendResult(true, "PRT-2026-000001", null));
    }
}

public class PortalMessageTests
{
    private static readonly DateTime T0 = new(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);

    private static PortalMessage NewMessage(int maxAttempts)
    {
        var m = new PortalMessage { MessageType = PortalMessage.ConclusionType, PayloadJson = "{}" };
        m.ScheduleFirstAttempt(T0, maxAttempts);
        return m;
    }

    [Fact]
    public void Backoff_doubles_and_is_capped()
    {
        var baseDelay = TimeSpan.FromSeconds(5);
        Assert.Equal(TimeSpan.FromSeconds(5), PortalMessage.Backoff(1, baseDelay));
        Assert.Equal(TimeSpan.FromSeconds(10), PortalMessage.Backoff(2, baseDelay));
        Assert.Equal(TimeSpan.FromSeconds(40), PortalMessage.Backoff(4, baseDelay));
        Assert.Equal(TimeSpan.FromMinutes(5), PortalMessage.Backoff(20, baseDelay));
    }

    [Fact]
    public void Message_fails_after_attempt_limit_and_can_be_retried_manually()
    {
        var m = NewMessage(maxAttempts: 2);

        m.RecordFailure("503", T0, T0, TimeSpan.FromSeconds(5));
        Assert.Equal(PortalMessageStatus.Pending, m.Status);
        Assert.Equal(T0.AddSeconds(5), m.NextAttemptAt);

        m.RecordFailure("503", T0, T0, TimeSpan.FromSeconds(5));
        Assert.Equal(PortalMessageStatus.Failed, m.Status);

        m.Retry(T0.AddMinutes(1), maxAttempts: 2);
        Assert.Equal(PortalMessageStatus.Pending, m.Status);
        m.RecordSuccess("PRT-1", T0, T0.AddMilliseconds(30));

        Assert.Equal(PortalMessageStatus.Delivered, m.Status);
        Assert.Equal(3, m.Attempts);
        Assert.Equal([1, 2, 3], m.AttemptLog.Select(a => a.AttemptNumber));
        Assert.Throws<DomainException>(() => m.Retry(T0, 2)); // доставленное повторять нельзя
    }
}

public class PortalOutboxProcessorTests
{
    private static readonly IOptions<PortalOptions> Options =
        Microsoft.Extensions.Options.Options.Create(new PortalOptions { MaxAttempts = 5, BaseDelaySeconds = 5 });

    /// <summary>Дело с подписанным заключением и сообщением в очереди.</summary>
    private static async Task<(string Db, Guid CaseId)> SeedSignedCaseWithMessageAsync(DateTime now)
    {
        var dbName = Guid.NewGuid().ToString();
        var c = ConclusionTests.CaseReadyForConclusion();
        var k = ConclusionTests.Frozen(c);
        k.AddSignature(ConclusionTests.Sig(k, Roles.GroupLead), now);
        k.AddSignature(ConclusionTests.Sig(k, Roles.Signer), now);
        c.CompleteSigning();

        var message = new PortalMessage
        {
            ExpertCaseId = c.Id,
            ConclusionId = k.Id,
            MessageType = PortalMessage.ConclusionType,
            PayloadJson = PortalPayload.ForConclusion(c, k),
            CreatedAt = now,
            ExpertOrganizationId = c.ExpertOrganizationId,
            CustomerOrganizationId = c.CustomerOrganizationId
        };
        message.ScheduleFirstAttempt(now, Options.Value.MaxAttempts);

        await using var db = TestDb.Create(dbName, c.ExpertOrganizationId);
        db.Projects.Add(c.Project!);
        db.PortalMessages.Add(message);
        await db.SaveChangesAsync();
        return (dbName, c.Id);
    }

    private static PortalOutboxProcessor Processor(Expertise.Infrastructure.Persistence.AppDbContext db,
        IPortalGateway portal, TimeProvider clock) =>
        new(db, portal, new AuditService(db, new FakeCurrentUser(null), clock),
            new Expertise.Infrastructure.Notifications.Notifier(db, new FakeCurrentUser(null), clock), Options, clock,
            NullLogger<PortalOutboxProcessor>.Instance);

    [Fact]
    public async Task Failed_attempts_are_retried_with_backoff_until_receipt()
    {
        var clock = new ManualClock(ConclusionTests.Now);
        var (dbName, caseId) = await SeedSignedCaseWithMessageAsync(clock.Now);
        var portal = new ScriptedPortal(failuresBeforeSuccess: 2);

        // Как и настоящий фоновый сервис, каждый такт — новый контекст БД без пользователя.
        async Task<int> Tick()
        {
            await using var db = TestDb.Create(dbName, organizationId: null);
            return await Processor(db, portal, clock).ProcessDueAsync();
        }

        Assert.Equal(1, await Tick());  // 1-я попытка: 503
        Assert.Equal(0, await Tick());  // пауза ещё не прошла
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await Tick());  // 2-я попытка: 503
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await Tick());  // теперь пауза 10 с
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await Tick());  // 3-я попытка: квитанция

        await using var check = TestDb.Create(dbName, organizationId: null);
        var message = await check.PortalMessages.IgnoreQueryFilters().Include(m => m.AttemptLog).SingleAsync();
        var c = await check.ExpertCases.IgnoreQueryFilters().SingleAsync(x => x.Id == caseId);
        var audit = await check.AuditEvents.IgnoreQueryFilters().Select(a => a.Action).ToListAsync();

        Assert.Equal(PortalMessageStatus.Delivered, message.Status);
        Assert.Equal("PRT-2026-000001", message.PortalReceipt);
        Assert.Equal([1, 2, 3], message.AttemptLog.OrderBy(a => a.RequestAt).Select(a => a.AttemptNumber));
        Assert.True(message.AttemptLog.OrderBy(a => a.RequestAt).Last().Success);
        Assert.Equal(CaseStatus.SentToPortal, c.Status);
        Assert.All(portal.Calls, id => Assert.Equal(message.CorrelationId, id)); // один и тот же correlationId
        Assert.Equal(2, audit.Count(a => a == "Portal.AttemptFailed"));
        Assert.Contains("Portal.Delivered", audit);
    }

    [Fact]
    public async Task Portal_that_is_down_moves_message_to_failed_and_case_stays_signed()
    {
        var clock = new ManualClock(ConclusionTests.Now);
        var (dbName, caseId) = await SeedSignedCaseWithMessageAsync(clock.Now);

        var portal = new ScriptedPortal(failuresBeforeSuccess: int.MaxValue);
        for (var i = 0; i < 10; i++)
        {
            await using var db = TestDb.Create(dbName, organizationId: null);
            await Processor(db, portal, clock).ProcessDueAsync();
            clock.Advance(TimeSpan.FromMinutes(5));
        }

        await using var check = TestDb.Create(dbName, organizationId: null);
        var message = await check.PortalMessages.IgnoreQueryFilters().SingleAsync();
        var c = await check.ExpertCases.IgnoreQueryFilters().SingleAsync(x => x.Id == caseId);

        Assert.Equal(PortalMessageStatus.Failed, message.Status);
        Assert.Equal(Options.Value.MaxAttempts, message.Attempts);
        Assert.Equal(CaseStatus.Signed, c.Status);
    }

    [Fact]
    public async Task Other_organization_does_not_see_portal_messages()
    {
        var (dbName, _) = await SeedSignedCaseWithMessageAsync(ConclusionTests.Now);
        await using var db = TestDb.Create(dbName, Guid.NewGuid());
        Assert.Empty(await db.PortalMessages.ToListAsync());
    }
}
