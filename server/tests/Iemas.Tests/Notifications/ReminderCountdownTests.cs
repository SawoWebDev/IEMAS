using Iemas.Application.Common.Interfaces;
using Iemas.Application.Notifications;
using Iemas.Domain.Cases;
using Iemas.Domain.Identity;
using Iemas.Domain.Notifications;
using Iemas.Tests.TestSupport;
using Xunit;

namespace Iemas.Tests.Notifications;

/// <summary>Reminder pop-ups say when the next reminder, or the escalation, is due.</summary>
public class ReminderCountdownTests
{
    private static readonly TimeZoneInfo Manila = TimeZoneInfo.FindSystemTimeZoneById("Asia/Manila");

    [Fact]
    public void SameDay_ShowsTheClockTimeInTheBusinessZone_AndTheTimeLeft()
    {
        var now = new DateTimeOffset(2026, 12, 2, 9, 30, 0, TimeSpan.Zero);   // 5:30 PM in Manila

        Assert.Equal("6:30 PM (in 1h 0m)", NotificationService.DescribeCountdown(now, now.AddHours(1), Manila));
    }

    [Fact]
    public void UnderAMinute_SaysSo()
    {
        var now = new DateTimeOffset(2026, 12, 2, 9, 30, 0, TimeSpan.Zero);

        Assert.Equal("5:30 PM (in under a minute)", NotificationService.DescribeCountdown(now, now.AddSeconds(20), Manila));
    }

    [Fact]
    public void NextDay_NamesTheDay_AndALaterDayGivesTheDate()
    {
        var now = new DateTimeOffset(2026, 12, 2, 9, 30, 0, TimeSpan.Zero);   // Wed 5:30 PM Manila

        Assert.StartsWith("tomorrow 8:30 AM", NotificationService.DescribeCountdown(now, now.AddHours(15), Manila));
        Assert.StartsWith("Mon 7 Dec 8:30 AM", NotificationService.DescribeCountdown(now, now.AddDays(4).AddHours(15), Manila));
    }

    [Fact]
    public async Task TheNote_IsAddedAfterTheTemplateText_OnTheRealPopUp()
    {
        using var db = TestDbContext.CreateNew();
        var owner = new Employee { FullName = "James Rafael Boroy", Email = "rafael.boroy@sawo.com" };
        db.Employees.Add(owner);
        var theCase = new Case
        {
            CaseNumber = "CASE-000090", EmailAccountId = Guid.NewGuid(), CustomerEmailAddress = "elena@customer.example",
            Subject = "Quotation request", NormalizedSubject = "Quotation request", OwnerEmployeeId = owner.Id,
            WorkStatus = CaseWorkStatus.ActionRequired, ReplyStatus = CaseReplyStatus.AwaitingReply,
            FirstEmailReceivedAt = DateTimeOffset.UtcNow.AddHours(-1), LastActivityAt = DateTimeOffset.UtcNow,
        };
        db.Cases.Add(theCase);
        await db.SaveChangesAsync();
        var dispatcher = new FakeAgentNotificationDispatcher();

        await new NotificationService(db, dispatcher).SendForCaseAsync(
            NotificationType.EscalationWarning, theCase, AgentPushCommandType.ShowReminder, 2, CancellationToken.None,
            appendNote: "LAST reminder, sent 5:30 PM. Escalation to your supervisor: 6:30 PM (in 1h 0m), unless you reply.");

        var message = Assert.Single(dispatcher.Sent).Command.Message!;
        Assert.Contains("will be escalated", message);
        Assert.EndsWith("Escalation to your supervisor: 6:30 PM (in 1h 0m), unless you reply.", message);
        Assert.Contains("\n", message);
    }

    [Fact]
    public async Task WithoutANote_TheMessageIsUnchanged()
    {
        using var db = TestDbContext.CreateNew();
        var owner = new Employee { FullName = "James Rafael Boroy", Email = "rafael.boroy@sawo.com" };
        db.Employees.Add(owner);
        var theCase = new Case
        {
            CaseNumber = "CASE-000091", EmailAccountId = Guid.NewGuid(), CustomerEmailAddress = "elena@customer.example",
            Subject = "Quotation request", NormalizedSubject = "Quotation request", OwnerEmployeeId = owner.Id,
            WorkStatus = CaseWorkStatus.ActionRequired, ReplyStatus = CaseReplyStatus.AwaitingReply,
            FirstEmailReceivedAt = DateTimeOffset.UtcNow.AddHours(-1), LastActivityAt = DateTimeOffset.UtcNow,
        };
        db.Cases.Add(theCase);
        await db.SaveChangesAsync();
        var dispatcher = new FakeAgentNotificationDispatcher();

        await new NotificationService(db, dispatcher).SendForCaseAsync(
            NotificationType.Reminder, theCase, AgentPushCommandType.ShowReminder, 1, CancellationToken.None);

        Assert.DoesNotContain("\n", Assert.Single(dispatcher.Sent).Command.Message!);
    }
}
