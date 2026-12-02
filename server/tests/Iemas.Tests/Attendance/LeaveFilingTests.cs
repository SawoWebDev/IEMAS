using Iemas.Application.Attendance;
using Iemas.Application.Common.Interfaces;
using Iemas.Application.Notifications;
using Iemas.Domain.Identity;
using Iemas.Tests.TestSupport;
using Xunit;

namespace Iemas.Tests.Attendance;

/// <summary>An agent files leave from the IEMAS Agent on their PC; their supervisor gets a pop-up for it.</summary>
public class LeaveFilingTests
{
    private sealed class RecordingEmailSender : IEscalationEmailSender
    {
        public List<OutboundEmail> Sent { get; } = new();
        public Task<OutboundEmailResult> SendAsync(OutboundEmail email, CancellationToken cancellationToken)
        {
            Sent.Add(email);
            return Task.FromResult(new OutboundEmailResult(true, "id", null));
        }
    }

    private static async Task<(TestDbContext Db, Employee Boss, Employee Rafael, Employee Ana, FakeAgentNotificationDispatcher Pushes, RecordingEmailSender Mail, AttendanceService Service)> SeedAsync()
    {
        var db = TestDbContext.CreateNew();
        var boss = new Employee { FullName = "Jeremiah Rodriguez", Email = "jeremiah.rodriguez@sawo.com", IsManagement = true };
        var rafael = new Employee { FullName = "James Rafael Boroy", Email = "rafael.boroy@sawo.com", SupervisorEmployeeId = boss.Id };
        var ana = new Employee { FullName = "Ana Alajid", Email = "ana.alajid@sawo.com", SupervisorEmployeeId = boss.Id };
        db.Employees.AddRange(boss, rafael, ana);
        await db.SaveChangesAsync();
        var pushes = new FakeAgentNotificationDispatcher();
        var mail = new RecordingEmailSender();
        return (db, boss, rafael, ana, pushes, mail, new AttendanceService(db, new NotificationService(db, pushes), mail, new NoOpAuditService()));
    }

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    [Fact]
    public async Task FiledFromThePc_SupervisorGetsAViewOnlyPopUp_AndAnEmail()
    {
        var w = await SeedAsync();
        using var _ = w.Db;

        var result = await w.Service.CreateAsync(new CreateAbsenceRequest(w.Rafael.Id, Today.AddDays(5), Today.AddDays(7), "Sick leave", null),
            w.Rafael.Email, DateTimeOffset.UtcNow, CancellationToken.None, filedByEmployee: true);

        Assert.True(result.Succeeded, result.Error);
        var push = Assert.Single(w.Pushes.Sent);
        Assert.Equal(w.Boss.Id, push.EmployeeId);
        Assert.Null(push.Command.CaseId);
        Assert.Equal("Leave filed: James Rafael Boroy", push.Command.Title);
        Assert.Contains("filed a leave: Sick leave", push.Command.Message);
        Assert.Contains("Nobody is covering", push.Command.Message);
        Assert.Equal("[IEMAS] Leave filed: James Rafael Boroy", Assert.Single(w.Mail.Sent).Subject);
    }

    [Fact]
    public async Task LoggedByAnAdmin_SupervisorIsToldWhoLoggedIt_AndWhoCovers()
    {
        var w = await SeedAsync();
        using var _ = w.Db;

        await w.Service.CreateAsync(new CreateAbsenceRequest(w.Rafael.Id, Today.AddDays(5), Today.AddDays(5), "Training", w.Ana.Id),
            "admin@sawo.com", DateTimeOffset.UtcNow, CancellationToken.None);

        var push = Assert.Single(w.Pushes.Sent);
        Assert.Contains("was logged as away by admin@sawo.com", push.Command.Message);
        Assert.Contains("Ana Alajid covers", push.Command.Message);
    }

    [Fact]
    public async Task WithdrawingOwnLeave_TellsTheSupervisor_ButSomeoneElsesCannotBeWithdrawn()
    {
        var w = await SeedAsync();
        using var _ = w.Db;
        var mine = (await w.Service.CreateAsync(new CreateAbsenceRequest(w.Rafael.Id, Today.AddDays(3), Today.AddDays(3), "Leave", null),
            w.Rafael.Email, DateTimeOffset.UtcNow, CancellationToken.None, filedByEmployee: true)).Value!;
        w.Pushes.Sent.Clear();

        Assert.False((await w.Service.CancelOwnAsync(w.Ana.Id, mine.Id, CancellationToken.None)).Succeeded);
        Assert.Empty(w.Pushes.Sent);

        Assert.True((await w.Service.CancelOwnAsync(w.Rafael.Id, mine.Id, CancellationToken.None)).Succeeded);
        Assert.Equal("Leave withdrawn: James Rafael Boroy", Assert.Single(w.Pushes.Sent).Command.Title);
        Assert.Empty(await w.Service.ListOwnAsync(w.Rafael.Id, DateTimeOffset.UtcNow, CancellationToken.None));
    }

    [Fact]
    public async Task ListOwn_ShowsOnlyTheirCurrentAndComingLeaves()
    {
        var w = await SeedAsync();
        using var _ = w.Db;
        await w.Service.CreateAsync(new CreateAbsenceRequest(w.Rafael.Id, Today, Today, "Leave", null), w.Rafael.Email, DateTimeOffset.UtcNow, CancellationToken.None, true);
        await w.Service.CreateAsync(new CreateAbsenceRequest(w.Ana.Id, Today, Today, "Leave", null), w.Ana.Email, DateTimeOffset.UtcNow, CancellationToken.None, true);

        var own = await w.Service.ListOwnAsync(w.Rafael.Id, DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.Equal("Now", Assert.Single(own).State);
    }
}
