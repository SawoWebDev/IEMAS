using Iemas.Application.Agents;
using Iemas.Application.Agents.Dtos;
using Iemas.Application.Common.Interfaces;
using Iemas.Application.Notifications;
using Iemas.Domain.Agents;
using Iemas.Domain.Cases;
using Iemas.Domain.Identity;
using Iemas.Domain.Notifications;
using Iemas.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Iemas.Tests.Agents;

/// <summary>
/// The Supervisor installer: a Supervisor has no mailbox, installs the Agent with a personal installer key, and is
/// shown escalations as view-only pop-ups (no case id, so no Open Case / Acknowledge buttons).
/// </summary>
public class SupervisorAgentTests
{
    private static readonly Guid AdminId = Guid.NewGuid();

    private static AgentRegistrationService Registration(TestDbContext db) =>
        new(db, new FakeAgentTokenService(), new PassThroughEncryptionService(), new NoOpAuditService());

    private static AgentInstallKeyService Keys(TestDbContext db) => new(db, new NoOpAuditService());

    private static CreateInstallPackageRequest Package(string? email) => new(email, "https://172.16.2.68:8443", true, 7, 3);

    private static RegisterAgentRequest Register(string email, string? key) => new(email, "SUPERVISOR-PC", "https://172.16.2.68:8443", "1.5.0", null, key);

    private static (TestDbContext Db, Employee Supervisor, Employee Agent) Seed()
    {
        var db = TestDbContext.CreateNew();
        var supervisor = new Employee { FullName = "Jeremiah Rodriguez", Email = "jeremiah.rodriguez@sawo.com", IsActive = true, IsManagement = true };
        var agent = new Employee { FullName = "James Rafael Boroy", Email = "rafael.boroy@sawo.com", IsActive = true, SupervisorEmployeeId = supervisor.Id };
        db.Employees.AddRange(supervisor, agent);
        db.SaveChanges();
        return (db, supervisor, agent);
    }

    private static Case NewCase(Guid ownerId) => new()
    {
        CaseNumber = "CASE-000086",
        EmailAccountId = Guid.NewGuid(),
        CustomerEmailAddress = "elena@customer.example",
        CustomerDisplayName = "Elena Reyes",
        Subject = "Quotation request",
        NormalizedSubject = "Quotation request",
        OwnerEmployeeId = ownerId,
        WorkStatus = CaseWorkStatus.ActionRequired,
        ReplyStatus = CaseReplyStatus.AwaitingReply,
        FirstEmailReceivedAt = DateTimeOffset.UtcNow.AddHours(-1),
        LastActivityAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task SupervisorWithoutMailbox_GetsAnInstaller_AndTheirPcIsApprovedForThem()
    {
        var (db, supervisor, _) = Seed();
        using var _db = db;
        var created = await Keys(db).CreateAsync(Package("jeremiah.rodriguez@sawo.com"), AdminId, CancellationToken.None);
        Assert.True(created.Succeeded, created.Error);
        Assert.StartsWith("Supervisor: ", created.Value!.Key.Label);

        var result = await Registration(db).RegisterAsync(Register("jeremiah.rodriguez@sawo.com", created.Value.RawKey), "10.0.0.9", CancellationToken.None);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(AgentRegistrationStatus.Approved, result.Value!.Status);
        Assert.Equal(supervisor.Id, (await db.Agents.SingleAsync()).EmployeeId);
    }

    [Fact]
    public async Task InstallerForAnEmployeeWhoIsNeitherAMailboxOwnerNorASupervisor_IsRefused()
    {
        var (db, _, _) = Seed();
        using var _db = db;

        var created = await Keys(db).CreateAsync(Package("rafael.boroy@sawo.com"), AdminId, CancellationToken.None);

        Assert.False(created.Succeeded);
        Assert.Contains("not a monitored mailbox or a Supervisor", created.Error);
    }

    [Fact]
    public async Task SupervisorAddress_CannotRegisterWithoutAKey_OrWithACompanyWideKey()
    {
        var (db, _, _) = Seed();
        using var _db = db;

        var noKey = await Registration(db).RegisterAsync(Register("jeremiah.rodriguez@sawo.com", null), null, CancellationToken.None);
        Assert.False(noKey.Succeeded);

        // A key that is not tied to one address ("any monitored mailbox") must not enrol a Supervisor.
        var anyMailbox = (await Keys(db).CreateAsync(Package(null), AdminId, CancellationToken.None)).Value!;
        var withAnyKey = await Registration(db).RegisterAsync(Register("jeremiah.rodriguez@sawo.com", anyMailbox.RawKey), null, CancellationToken.None);
        Assert.False(withAnyKey.Succeeded);
        Assert.Empty(await db.Agents.ToListAsync());
    }

    [Fact]
    public async Task EscalationAlert_IsAViewOnlyPopUp_WithNoCaseId()
    {
        var (db, supervisor, agent) = Seed();
        using var _db = db;
        var theCase = NewCase(agent.Id);
        db.Cases.Add(theCase);
        await db.SaveChangesAsync();
        var dispatcher = new FakeAgentNotificationDispatcher();

        var outcome = await new NotificationService(db, dispatcher)
            .SendEscalationAlertToSupervisorAsync(theCase, supervisor.Id, agent.FullName, 1, CancellationToken.None);

        Assert.Equal(NotificationSendOutcome.Sent, outcome);
        var push = Assert.Single(dispatcher.Sent);
        Assert.Equal(supervisor.Id, push.EmployeeId);
        Assert.Null(push.Command.CaseId);
        Assert.Equal("CASE-000086", push.Command.CaseNumber);
        Assert.Contains("Escalated", push.Command.Title);
        Assert.Contains("James Rafael Boroy", push.Command.Message);
        Assert.Equal(NotificationDeliveryStatus.Sent, (await db.Notifications.SingleAsync()).Status);
    }

    [Fact]
    public async Task EscalationAlert_NeverGoesToTheCaseOwner()
    {
        var (db, _, agent) = Seed();
        using var _db = db;
        var theCase = NewCase(agent.Id);
        db.Cases.Add(theCase);
        await db.SaveChangesAsync();
        var dispatcher = new FakeAgentNotificationDispatcher();

        var outcome = await new NotificationService(db, dispatcher)
            .SendEscalationAlertToSupervisorAsync(theCase, agent.Id, agent.FullName, 1, CancellationToken.None);

        Assert.Equal(NotificationSendOutcome.NoRecipient, outcome);
        Assert.Empty(dispatcher.Sent);
    }

    [Fact]
    public async Task SupervisorPcOff_AlertIsQueued_AndShownViewOnlyWhenTheAgentConnects()
    {
        var (db, supervisor, agent) = Seed();
        using var _db = db;
        var theCase = NewCase(agent.Id);
        db.Cases.Add(theCase);
        await db.SaveChangesAsync();
        var dispatcher = new FakeAgentNotificationDispatcher { ConnectedAgentCount = 0 };
        var service = new NotificationService(db, dispatcher);

        var outcome = await service.SendEscalationAlertToSupervisorAsync(theCase, supervisor.Id, agent.FullName, 1, CancellationToken.None);
        Assert.Equal(NotificationSendOutcome.Queued, outcome);

        dispatcher.ConnectedAgentCount = 1;
        dispatcher.Sent.Clear();
        var shown = await service.DeliverMissedAsync(supervisor.Id, CancellationToken.None);

        Assert.Equal(1, shown);
        Assert.Null(Assert.Single(dispatcher.Sent).Command.CaseId);
    }

    [Fact]
    public async Task OwnersQueuedPopUp_StillOpensTheCase()
    {
        var (db, _, agent) = Seed();
        using var _db = db;
        var theCase = NewCase(agent.Id);
        db.Cases.Add(theCase);
        db.Notifications.Add(new Notification
        {
            EmployeeId = agent.Id, CaseId = theCase.Id, Type = NotificationType.NewEmail, Title = "New email", Message = "x",
            Status = NotificationDeliveryStatus.Queued,
        });
        await db.SaveChangesAsync();
        var dispatcher = new FakeAgentNotificationDispatcher();

        await new NotificationService(db, dispatcher).DeliverMissedAsync(agent.Id, CancellationToken.None);

        Assert.Equal(theCase.Id, Assert.Single(dispatcher.Sent).Command.CaseId);
    }
}
