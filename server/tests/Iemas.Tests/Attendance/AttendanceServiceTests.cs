using Iemas.Application.Attendance;
using Iemas.Application.Common.Interfaces;
using Iemas.Application.Notifications;
using Iemas.Domain.Agents;
using Iemas.Domain.Cases;
using Iemas.Domain.Identity;
using Iemas.Domain.Notifications;
using Iemas.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Iemas.Tests.Attendance;

/// <summary>
/// Absences logged by an administrator (also in advance) and the daily "PC not on" check. With no Reminder Policy the
/// business calendar is 08:00-17:00 UTC on weekdays, so with the default 60 minutes a PC counts as late after 09:00.
/// </summary>
public class AttendanceServiceTests
{
    // Wednesday 2 Dec 2026.
    private static readonly DateOnly Wednesday = new(2026, 12, 2);
    private static DateTimeOffset At(DateOnly day, int hour, int minute = 0) => new(day.Year, day.Month, day.Day, hour, minute, 0, TimeSpan.Zero);

    private sealed class RecordingEmailSender : IEscalationEmailSender
    {
        public List<OutboundEmail> Sent { get; } = new();
        public Task<OutboundEmailResult> SendAsync(OutboundEmail email, CancellationToken cancellationToken)
        {
            Sent.Add(email);
            return Task.FromResult(new OutboundEmailResult(true, "id", null));
        }
    }

    private sealed record World(TestDbContext Db, Employee Boss, Employee Rafael, Employee Ana, FakeAgentNotificationDispatcher Dispatcher,
        RecordingEmailSender Email, AttendanceService Service);

    private static async Task<World> SeedAsync()
    {
        var db = TestDbContext.CreateNew();
        var boss = new Employee { FullName = "Jeremiah Rodriguez", Email = "jeremiah.rodriguez@sawo.com", IsManagement = true };
        var rafael = new Employee { FullName = "James Rafael Boroy", Email = "rafael.boroy@sawo.com", SupervisorEmployeeId = boss.Id };
        var ana = new Employee { FullName = "Ana Alajid", Email = "ana.alajid@sawo.com", SupervisorEmployeeId = boss.Id };
        db.Employees.AddRange(boss, rafael, ana);
        await db.SaveChangesAsync();
        var dispatcher = new FakeAgentNotificationDispatcher();
        var email = new RecordingEmailSender();
        return new World(db, boss, rafael, ana, dispatcher, email,
            new AttendanceService(db, new NotificationService(db, dispatcher), email, new NoOpAuditService()));
    }

    private static Agent Pc(Guid employeeId, DateTimeOffset? lastSeen) => new()
    {
        ClientName = "PC", EnrollmentEmailAddress = "x@sawo.com", EmployeeId = employeeId,
        RegistrationStatus = AgentRegistrationStatus.Approved, RegistrationRequestToken = Guid.NewGuid().ToString(),
        LastHeartbeatAt = lastSeen, LastConnectedAt = lastSeen,
    };

    private static Case OpenCase(Guid ownerId, string number) => new()
    {
        CaseNumber = number, EmailAccountId = Guid.NewGuid(), CustomerEmailAddress = "elena@customer.example",
        Subject = "Quotation request", NormalizedSubject = "Quotation request", OwnerEmployeeId = ownerId,
        WorkStatus = CaseWorkStatus.ActionRequired, ReplyStatus = CaseReplyStatus.AwaitingReply,
        FirstEmailReceivedAt = DateTimeOffset.UtcNow.AddHours(-1), LastActivityAt = DateTimeOffset.UtcNow,
    };

    // ------------------------------------------------------------------ logging absences

    [Fact]
    public async Task AdvanceFiling_IsAccepted_AndShownAsUpcoming()
    {
        var w = await SeedAsync();
        using var _ = w.Db;

        var result = await w.Service.CreateAsync(new CreateAbsenceRequest(w.Rafael.Id, Wednesday.AddDays(7), Wednesday.AddDays(9), "Leave", null),
            "admin@sawo.com", At(Wednesday, 3), CancellationToken.None);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("Upcoming", result.Value!.State);
        Assert.Equal("admin@sawo.com", result.Value.CreatedByEmail);
    }

    [Fact]
    public async Task Refuses_BadDates_Overlaps_AndBadCovers()
    {
        var w = await SeedAsync();
        using var _ = w.Db;
        var now = At(Wednesday, 3);
        Task<Iemas.Application.Common.Result<AbsenceDto>> Create(Guid who, DateOnly from, DateOnly to, Guid? cover = null) =>
            w.Service.CreateAsync(new CreateAbsenceRequest(who, from, to, "Leave", cover), "admin@sawo.com", now, CancellationToken.None);

        Assert.Contains("before the first day", (await Create(w.Rafael.Id, Wednesday.AddDays(2), Wednesday)).Error);
        Assert.Contains("already over", (await Create(w.Rafael.Id, Wednesday.AddDays(-3), Wednesday.AddDays(-1))).Error);
        Assert.Contains("for themselves", (await Create(w.Rafael.Id, Wednesday, Wednesday, w.Rafael.Id)).Error);
        Assert.Contains("is a Supervisor", (await Create(w.Rafael.Id, Wednesday, Wednesday, w.Boss.Id)).Error);

        Assert.True((await Create(w.Rafael.Id, Wednesday, Wednesday.AddDays(2))).Succeeded);
        Assert.Contains("already logged as away", (await Create(w.Rafael.Id, Wednesday.AddDays(1), Wednesday.AddDays(4))).Error);
        // Rafael cannot cover for Ana while he is away himself.
        Assert.Contains("also away", (await Create(w.Ana.Id, Wednesday.AddDays(1), Wednesday.AddDays(1), w.Rafael.Id)).Error);
    }

    // ------------------------------------------------------------------ while away

    [Fact]
    public async Task AwayWithoutCover_NoPopUpForThem_SupervisorIsToldAboutTheNewInquiry()
    {
        var w = await SeedAsync();
        using var _ = w.Db;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await w.Service.CreateAsync(new CreateAbsenceRequest(w.Rafael.Id, today, today.AddDays(2), "Sick", null), "admin@sawo.com", DateTimeOffset.UtcNow, CancellationToken.None);
        w.Dispatcher.Sent.Clear();   // the "Leave filed" notice to the supervisor (covered in LeaveFilingTests)
        var theCase = OpenCase(w.Rafael.Id, "CASE-000100");
        w.Db.Cases.Add(theCase);
        await w.Db.SaveChangesAsync();

        var outcome = await new NotificationService(w.Db, w.Dispatcher)
            .SendForCaseAsync(NotificationType.NewEmail, theCase, AgentPushCommandType.ShowCase, null, CancellationToken.None, Guid.NewGuid());

        Assert.Equal(NotificationSendOutcome.Suppressed, outcome);
        var push = Assert.Single(w.Dispatcher.Sent);
        Assert.Equal(w.Boss.Id, push.EmployeeId);                 // only the supervisor sees a pop-up
        Assert.Null(push.Command.CaseId);                          // view-only
        Assert.Contains("away", push.Command.Message);
        var hidden = await w.Db.Notifications.SingleAsync(n => n.EmployeeId == w.Rafael.Id);
        Assert.Equal(NotificationDeliveryStatus.Cancelled, hidden.Status);
        Assert.Contains("is away", hidden.FailureReason);
    }

    [Fact]
    public async Task AwayWithCover_OpenInquiriesMoveToTheCover_WhoGetsAPopUp()
    {
        var w = await SeedAsync();
        using var _ = w.Db;
        var mine = OpenCase(w.Rafael.Id, "CASE-000101");
        var closed = OpenCase(w.Rafael.Id, "CASE-000102");
        closed.WorkStatus = CaseWorkStatus.Completed;
        w.Db.Cases.AddRange(mine, closed);
        await w.Db.SaveChangesAsync();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        var created = await w.Service.CreateAsync(new CreateAbsenceRequest(w.Rafael.Id, today, today, "Training", w.Ana.Id),
            "admin@sawo.com", DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.True(created.Succeeded, created.Error);
        Assert.Equal(w.Ana.Id, (await w.Db.Cases.SingleAsync(c => c.Id == mine.Id)).OwnerEmployeeId);
        Assert.Equal(w.Rafael.Id, (await w.Db.Cases.SingleAsync(c => c.Id == closed.Id)).OwnerEmployeeId);   // finished ones stay
        Assert.Contains(w.Dispatcher.Sent, s => s.EmployeeId == w.Ana.Id && s.Command.CaseId == mine.Id);
        Assert.Contains(await w.Db.CaseEvents.ToListAsync(), e => e.CaseId == mine.Id && e.Detail.Contains("covers while"));
    }

    [Fact]
    public async Task CancelledAbsence_NoLongerApplies()
    {
        var w = await SeedAsync();
        using var _ = w.Db;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var created = (await w.Service.CreateAsync(new CreateAbsenceRequest(w.Rafael.Id, today, today, "Leave", null), "admin@sawo.com", DateTimeOffset.UtcNow, CancellationToken.None)).Value!;

        Assert.True((await w.Service.CancelAsync(created.Id, "admin@sawo.com", CancellationToken.None)).Succeeded);

        Assert.Null(await AbsenceLookup.FindActiveAsync(w.Db, w.Rafael.Id, DateTimeOffset.UtcNow, CancellationToken.None));
    }

    // ------------------------------------------------------------------ PC not on

    [Fact]
    public async Task PcNotOnByTheExpectedTime_SupervisorIsToldOnce_ByPopUpAndEmail()
    {
        var w = await SeedAsync();
        using var _ = w.Db;
        w.Db.Agents.Add(Pc(w.Rafael.Id, At(Wednesday.AddDays(-1), 9)));    // last seen yesterday
        w.Db.Cases.Add(OpenCase(w.Rafael.Id, "CASE-000103"));
        await w.Db.SaveChangesAsync();

        var first = await w.Service.CheckPcsNotOnAsync(At(Wednesday, 9, 5), CancellationToken.None);
        var second = await w.Service.CheckPcsNotOnAsync(At(Wednesday, 9, 30), CancellationToken.None);

        Assert.Single(first);
        Assert.Empty(second);                                           // once per day
        var alert = await w.Db.AttendanceAlerts.SingleAsync();
        Assert.Equal(Wednesday, alert.Date);
        Assert.Equal(1, alert.OpenInquiries);
        Assert.True(alert.SupervisorNotified);
        var push = Assert.Single(w.Dispatcher.Sent);
        Assert.Equal(w.Boss.Id, push.EmployeeId);
        Assert.Contains("is not on yet", push.Command.Message);
        Assert.Contains("1 open inquiry", push.Command.Message);
        Assert.Equal("jeremiah.rodriguez@sawo.com", Assert.Single(w.Email.Sent).To.Single().Address);
    }

    [Fact]
    public async Task NoAlert_BeforeTheExpectedTime_WhenSeenToday_WhenAway_OrOnAWeekend()
    {
        var w = await SeedAsync();
        using var _ = w.Db;
        w.Db.Agents.Add(Pc(w.Rafael.Id, At(Wednesday.AddDays(-1), 9)));
        w.Db.Agents.Add(Pc(w.Ana.Id, At(Wednesday, 7, 55)));             // Ana's PC is on today
        await w.Db.SaveChangesAsync();

        Assert.Empty(await w.Service.CheckPcsNotOnAsync(At(Wednesday, 8, 30), CancellationToken.None));          // too early
        Assert.Empty(await w.Service.CheckPcsNotOnAsync(At(Wednesday.AddDays(3), 10), CancellationToken.None));  // Saturday

        await w.Service.CreateAsync(new CreateAbsenceRequest(w.Rafael.Id, Wednesday, Wednesday, "Leave", null), "admin@sawo.com", At(Wednesday, 3), CancellationToken.None);
        Assert.Empty(await w.Service.CheckPcsNotOnAsync(At(Wednesday, 10), CancellationToken.None));            // Rafael away, Ana on
    }

    [Fact]
    public async Task Overview_ShowsAwayOnTimeAndNotOnYet()
    {
        var w = await SeedAsync();
        using var _ = w.Db;
        var maria = new Employee { FullName = "Maria Santos", Email = "maria@sawo.com", SupervisorEmployeeId = w.Boss.Id };
        w.Db.Employees.Add(maria);
        w.Db.Agents.Add(Pc(w.Rafael.Id, At(Wednesday.AddDays(-1), 9)));
        w.Db.Agents.Add(Pc(w.Ana.Id, At(Wednesday, 8, 40)));
        w.Db.Agents.Add(Pc(maria.Id, null));
        await w.Db.SaveChangesAsync();
        await w.Service.CreateAsync(new CreateAbsenceRequest(maria.Id, Wednesday, Wednesday.AddDays(1), "Sick", null), "admin@sawo.com", At(Wednesday, 3), CancellationToken.None);

        var overview = await w.Service.GetOverviewAsync(At(Wednesday, 9, 30), CancellationToken.None);

        Assert.True(overview.WorkingDay);
        Assert.Equal("9:00 AM", overview.ExpectedBy);
        Assert.Equal("NotOnYet", overview.People.Single(p => p.EmployeeId == w.Rafael.Id).Status);
        Assert.Equal("Offline", overview.People.Single(p => p.EmployeeId == w.Ana.Id).Status);   // on at 8:40, no heartbeat in the last 10 min
        Assert.Equal("Away", overview.People.Single(p => p.EmployeeId == maria.Id).Status);
        Assert.DoesNotContain(overview.People, p => p.EmployeeId == w.Boss.Id);                   // Supervisors are not listed
        Assert.Single(overview.Absences);
    }
}
