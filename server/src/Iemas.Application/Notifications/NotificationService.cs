using System.Text.RegularExpressions;
using Iemas.Application.Common.Interfaces;
using Iemas.Application.Operations;
using Iemas.Domain.Cases;
using Iemas.Domain.Notifications;
using Iemas.Domain.Operations;
using Iemas.Domain.Reminders;
using Microsoft.EntityFrameworkCore;

namespace Iemas.Application.Notifications;

public enum NotificationSendOutcome
{
    Sent,
    Queued,
    Suppressed,
    TemplateDisabled,
    NoRecipient,

    /// <summary>A notification of this type was already raised for this email on this case (retry or concurrent run).</summary>
    Duplicate,
}

public static class NotificationTemplateDefaults
{
    public static readonly IReadOnlyList<string> SupportedVariables = new[]
    {
        "employee_name", "email_subject", "sender_name", "sender_email", "received_at",
        "ai_summary", "elapsed_time", "reminder_count", "case_id", "latest_subject", "unanswered_count",
    };

    /// <summary>Requirements §52 example wording.</summary>
    public static NotificationTemplate For(NotificationType type) => type switch
    {
        NotificationType.NewEmail => Create(type, "New Email",
            "Hey {{employee_name}}, you have a new email received from {{sender_email}}: \"{{email_subject}}\". Please check."),
        NotificationType.FirstReminder => Create(type, "Reminder",
            "Hey {{employee_name}}, have you replied already to the email you received last time? (\"{{email_subject}}\" from {{sender_email}})"),
        NotificationType.Reminder => Create(type, "Reminder",
            "Hey {{employee_name}}, you haven't replied to the email \"{{email_subject}}\" from {{sender_email}}. Please reply."),
        NotificationType.Overdue => Create(type, "Overdue",
            "Overdue: \"{{email_subject}}\" from {{sender_name}} ({{sender_email}}), received {{received_at}}, outstanding for {{elapsed_time}}. Summary: {{ai_summary}}"),
        NotificationType.EscalationWarning => Create(type, "Escalation Warning",
            "Hey {{employee_name}}, \"{{email_subject}}\" ({{case_id}}) is still unresolved after {{reminder_count}} reminder(s). It will be escalated if it remains unresolved."),
        NotificationType.Escalation => Create(type, "Escalated",
            "\"{{email_subject}}\" ({{case_id}}) from {{sender_email}} has been escalated to management because it still needs your attention."),
        NotificationType.CustomerFollowUpDue => Create(type, "Follow-up may be needed",
            "Hey {{employee_name}}, {{sender_email}} has not replied to you about \"{{email_subject}}\" ({{case_id}}) for {{elapsed_time}}. Please follow up, or close the inquiry if it is settled."),
        NotificationType.ConfirmResolution => Create(type, "Please confirm: resolved?",
            "Hey {{employee_name}}, \"{{email_subject}}\" ({{case_id}}) from {{sender_email}} looks resolved. Please confirm it is resolved, or reject so monitoring continues."),
        NotificationType.UpdateRequested => Create(type, "Update needed",
            "Hey {{employee_name}}, \"{{email_subject}}\" ({{case_id}}) from {{sender_email}} has had no progress for {{elapsed_time}}. Please reply to the customer or update the inquiry."),
        // Title keeps the word "follow-up" so Agents on an older build still show a distinct FOLLOW UP badge
        // instead of NEW EMAIL; current Agents match "needs your response" and show NEEDS RESPONSE.
        NotificationType.CustomerWroteAgain => Create(type, "Customer follow-up: still needs your response",
            "Hey {{employee_name}}, {{sender_name}} wrote again on {{case_id}} and is still waiting for your reply "
            + "({{unanswered_count}} unanswered email(s), first one {{elapsed_time}} ago). Latest: \"{{latest_subject}}\"."),
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    private static NotificationTemplate Create(NotificationType type, string title, string message) =>
        new() { Type = type, Enabled = true, Title = title, MessageText = message };
}

/// <summary>
/// Requirements §51-§53, §104 — renders the editable template for a notification, records it
/// (committed before any push, per §76) and hands it to the Agent transport. A notification is a
/// record that something happened, never Action Required work in itself (§53).
/// </summary>
public class NotificationService
{
    private static readonly Regex VariablePattern = new(@"\{\{\s*([a-z_]+)\s*\}\}", RegexOptions.Compiled);

    private readonly IAppDbContext _db;
    private readonly IAgentNotificationDispatcher? _dispatcher;

    public NotificationService(IAppDbContext db, IAgentNotificationDispatcher? dispatcher = null)
    {
        _db = db;
        _dispatcher = dispatcher;
    }

    /// <param name="emailMessageId">
    /// The email this notification is about, when there is one. At most one notification per (case, email,
    /// type) is ever created: a job retried after a crash, or two overlapping runs, never alert the agent twice.
    /// </param>
    public async Task<NotificationSendOutcome> SendForCaseAsync(
        NotificationType type, Case targetCase, AgentPushCommandType pushType, int? reminderCount, CancellationToken cancellationToken,
        Guid? emailMessageId = null, string? appendNote = null)
    {
        if (targetCase.OwnerEmployeeId is not Guid employeeId)
        {
            return NotificationSendOutcome.NoRecipient;
        }

        if (emailMessageId is Guid forEmail
            && await _db.Notifications.AnyAsync(n => n.CaseId == targetCase.Id && n.EmailMessageId == forEmail && n.Type == type, cancellationToken))
        {
            return NotificationSendOutcome.Duplicate;
        }

        if ((await IgnoredSenderList.LoadAsync(_db, cancellationToken)).Matches(targetCase.CustomerEmailAddress))
        {
            return NotificationSendOutcome.Suppressed;
        }

        var template = await _db.NotificationTemplates.AsNoTracking().FirstOrDefaultAsync(t => t.Type == type, cancellationToken)
            ?? NotificationTemplateDefaults.For(type);
        if (!template.Enabled)
        {
            return NotificationSendOutcome.TemplateDisabled;
        }

        var variables = await BuildVariablesAsync(targetCase, employeeId, reminderCount, cancellationToken);
        var notification = new Notification
        {
            CaseId = targetCase.Id,
            EmployeeId = employeeId,
            Type = type,
            EmailMessageId = emailMessageId,
            Title = Render(template.Title, variables),
            // The note (a countdown to the next reminder or to the escalation) is added after the editable text,
            // so it also shows when an administrator has changed the template wording.
            Message = Render(template.MessageText, variables) + (string.IsNullOrWhiteSpace(appendNote) ? "" : "\n" + appendNote),
            Status = NotificationDeliveryStatus.Scheduled,
        };
        _db.Notifications.Add(notification);

        if (await _db.IsPausedAsync(PauseControl.AgentNotifications, cancellationToken))
        {
            notification.Status = NotificationDeliveryStatus.Cancelled;
            notification.FailureReason = "Suppressed: Agent Notifications are paused (Emergency Pause).";
            await SaveNewAsync(notification, cancellationToken);
            return NotificationSendOutcome.Suppressed;
        }

        // Someone logged as away is not flagged: the pop-up is kept in the history but not shown. A new inquiry
        // (or a customer writing again) is passed to their supervisor instead, so the customer is not forgotten.
        var away = await Attendance.AbsenceLookup.FindActiveAsync(_db, employeeId, DateTimeOffset.UtcNow, cancellationToken);
        if (away is not null)
        {
            notification.Status = NotificationDeliveryStatus.Cancelled;
            notification.FailureReason = $"Not shown: {variables["employee_name"]} is away ({Attendance.AbsenceLookup.Describe(away)}).";
            if (!await SaveNewAsync(notification, cancellationToken)) return NotificationSendOutcome.Duplicate;
            if (type is NotificationType.NewEmail or NotificationType.CustomerWroteAgain)
            {
                await TellSupervisorAboutAwayOwnerAsync(targetCase, employeeId, variables["employee_name"], away, cancellationToken);
            }
            return NotificationSendOutcome.Suppressed;
        }

        if (!await SaveNewAsync(notification, cancellationToken))
        {
            return NotificationSendOutcome.Duplicate;
        }

        var delivered = _dispatcher is null
            ? 0
            : await _dispatcher.NotifyEmployeeAsync(
                employeeId,
                new AgentPushCommand(pushType, targetCase.Id, targetCase.CaseNumber, notification.Title, notification.Message),
                cancellationToken);

        notification.DeliveredAgentCount = delivered;
        notification.Status = delivered > 0 ? NotificationDeliveryStatus.Sent : NotificationDeliveryStatus.Queued;
        notification.SentAt = delivered > 0 ? DateTimeOffset.UtcNow : null;
        notification.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);

        return delivered > 0 ? NotificationSendOutcome.Sent : NotificationSendOutcome.Queued;
    }

    /// <summary>
    /// Tells a supervisor (the person an escalation email goes to) with a view-only pop-up on their PC: the Case
    /// has been escalated to them. The push carries no case id, so the Agent shows the alert without Open Case /
    /// Acknowledge buttons (a supervisor does not own the Case and cannot act on it from the Agent). The email
    /// stays the primary channel: a supervisor whose PC is off, or who has no Agent, is simply not shown a pop-up.
    /// </summary>
    public async Task<NotificationSendOutcome> SendEscalationAlertToSupervisorAsync(
        Case targetCase, Guid supervisorEmployeeId, string? ownerName, int level, CancellationToken cancellationToken)
    {
        if (supervisorEmployeeId == targetCase.OwnerEmployeeId) return NotificationSendOutcome.NoRecipient;

        var title = $"Escalated to you: {targetCase.CaseNumber}";
        var customer = string.IsNullOrWhiteSpace(targetCase.CustomerDisplayName) ? targetCase.CustomerEmailAddress : targetCase.CustomerDisplayName;
        var message = $"{(string.IsNullOrWhiteSpace(ownerName) ? "The case owner" : ownerName)} has not replied to \"{targetCase.Subject}\" from {customer} "
            + $"(escalation level {level}). Details are in the escalation email sent to you.";

        return await SendViewOnlyNoticeAsync(supervisorEmployeeId, targetCase.Id, targetCase.CaseNumber, NotificationType.Escalation, title, message, cancellationToken);
    }

    /// <summary>An inquiry arrived for someone who is away with nobody covering: their supervisor gets a view-only pop-up.</summary>
    private async Task TellSupervisorAboutAwayOwnerAsync(Case targetCase, Guid ownerId, string ownerName, Domain.Identity.EmployeeAbsence away, CancellationToken cancellationToken)
    {
        var supervisorId = await _db.Employees.AsNoTracking().Where(e => e.Id == ownerId)
            .Select(e => e.SupervisorEmployeeId).FirstOrDefaultAsync(cancellationToken);
        if (supervisorId is not Guid id) return;
        var customer = string.IsNullOrWhiteSpace(targetCase.CustomerDisplayName) ? targetCase.CustomerEmailAddress : targetCase.CustomerDisplayName;
        await SendViewOnlyNoticeAsync(id, targetCase.Id, targetCase.CaseNumber, NotificationType.NewEmail,
            $"New inquiry for {ownerName} (away)",
            $"{ownerName} is away ({Attendance.AbsenceLookup.Describe(away)}) and nobody is covering. New: \"{targetCase.Subject}\" from {customer}. "
            + "Please handle it or reassign it in the CMS.",
            cancellationToken);
    }

    /// <summary>
    /// A view-only pop-up for someone who does not own the Case (a supervisor or a colleague): recorded, then pushed
    /// with no case id, so the Agent shows it without Open Case / Acknowledge buttons. <paramref name="caseId"/> only
    /// links the record to a Case for the history; it can be null for notices about a person (e.g. "PC not on yet").
    /// </summary>
    public async Task<NotificationSendOutcome> SendViewOnlyNoticeAsync(
        Guid employeeId, Guid? caseId, string? caseNumber, NotificationType type, string title, string message, CancellationToken cancellationToken)
    {
        if (_dispatcher is null) return NotificationSendOutcome.NoRecipient;

        var notification = new Notification
        {
            CaseId = caseId,
            EmployeeId = employeeId,
            Type = type,
            Title = title,
            Message = message,
            Status = NotificationDeliveryStatus.Scheduled,
        };
        _db.Notifications.Add(notification);

        if (await _db.IsPausedAsync(PauseControl.AgentNotifications, cancellationToken))
        {
            notification.Status = NotificationDeliveryStatus.Cancelled;
            notification.FailureReason = "Suppressed: Agent Notifications are paused (Emergency Pause).";
            await _db.SaveChangesAsync(cancellationToken);
            return NotificationSendOutcome.Suppressed;
        }
        await _db.SaveChangesAsync(cancellationToken);

        var delivered = await _dispatcher.NotifyEmployeeAsync(
            employeeId,
            new AgentPushCommand(AgentPushCommandType.ShowNotification, null, caseNumber, title, message),
            cancellationToken);

        notification.DeliveredAgentCount = delivered;
        notification.Status = delivered > 0 ? NotificationDeliveryStatus.Sent : NotificationDeliveryStatus.Queued;
        notification.SentAt = delivered > 0 ? DateTimeOffset.UtcNow : null;
        notification.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
        return delivered > 0 ? NotificationSendOutcome.Sent : NotificationSendOutcome.Queued;
    }

    /// <summary>
    /// Commits a new notification. When the unique (case, email, type) index refuses it because a concurrent
    /// run created the same notification first, the loser is dropped and false is returned.
    /// </summary>
    private async Task<bool> SaveNewAsync(Notification notification, CancellationToken cancellationToken)
    {
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException) when (notification.EmailMessageId is Guid forEmail)
        {
            if (_db is DbContext context) context.Entry(notification).State = EntityState.Detached;
            var existsNow = await _db.Notifications.AsNoTracking()
                .AnyAsync(n => n.CaseId == notification.CaseId && n.EmailMessageId == forEmail && n.Type == notification.Type, cancellationToken);
            if (!existsNow) throw;
            return false;
        }
    }

    /// <summary>How far back undelivered pop-ups are still worth showing when an Agent (re)connects.</summary>
    public static readonly TimeSpan MissedDeliveryWindow = TimeSpan.FromHours(24);

    /// <summary>At most this many missed pop-ups are shown at once, newest last, so a long absence doesn't flood the screen.</summary>
    public const int MissedDeliveryLimit = 5;

    /// <summary>
    /// Delivers pop-ups that were queued because none of the employee's Agents was connected, for Cases that
    /// still need attention. Called when an Agent connects. Each one is sent once: it is marked Sent on delivery.
    /// </summary>
    public async Task<int> DeliverMissedAsync(Guid employeeId, CancellationToken cancellationToken)
    {
        if (_dispatcher is null || await _db.IsPausedAsync(PauseControl.AgentNotifications, cancellationToken)) return 0;

        var since = DateTimeOffset.UtcNow - MissedDeliveryWindow;
        var missed = await _db.Notifications
            .Where(n => n.EmployeeId == employeeId && n.Status == NotificationDeliveryStatus.Queued && n.CreatedAt >= since
                        && n.Case != null
                        && n.Case.WorkStatus != CaseWorkStatus.Completed && n.Case.WorkStatus != CaseWorkStatus.Cancelled
                        && n.Case.ReplyStatus != CaseReplyStatus.Replied)
            .Include(n => n.Case)
            .OrderByDescending(n => n.CreatedAt)
            .Take(MissedDeliveryLimit)
            .ToListAsync(cancellationToken);

        var sent = 0;
        foreach (var notification in missed.OrderBy(n => n.CreatedAt))
        {
            var pushType = notification.Type switch
            {
                NotificationType.NewEmail or NotificationType.CustomerWroteAgain => AgentPushCommandType.ShowCase,
                NotificationType.FirstReminder or NotificationType.Reminder => AgentPushCommandType.ShowReminder,
                _ => AgentPushCommandType.ShowNotification,
            };
            var delivered = await _dispatcher.NotifyEmployeeAsync(
                employeeId,
                // A supervisor alert (the recipient is not the Case's owner) stays view-only: no case id, no buttons.
                new AgentPushCommand(pushType, notification.Case!.OwnerEmployeeId == employeeId ? notification.CaseId : null, notification.Case!.CaseNumber, notification.Title, notification.Message),
                cancellationToken);
            if (delivered == 0) break; // the Agent went away again; the rest stay queued for next time

            notification.DeliveredAgentCount = delivered;
            notification.Status = NotificationDeliveryStatus.Sent;
            notification.SentAt = DateTimeOffset.UtcNow;
            notification.UpdatedAt = notification.SentAt;
            sent++;
        }

        if (sent > 0) await _db.SaveChangesAsync(cancellationToken);
        return sent;
    }

    /// <summary>§104 ACKNOWLEDGED — the employee acknowledged the Case, so every still-open notification for it is acknowledged.</summary>
    public static async Task<int> AcknowledgeForCaseAsync(IAppDbContext db, Guid caseId, Guid employeeId, CancellationToken cancellationToken)
    {
        var open = await db.Notifications
            .Where(n => n.CaseId == caseId && n.EmployeeId == employeeId
                        && (n.Status == NotificationDeliveryStatus.Sent || n.Status == NotificationDeliveryStatus.Queued
                            || n.Status == NotificationDeliveryStatus.Delivered || n.Status == NotificationDeliveryStatus.Displayed))
            .ToListAsync(cancellationToken);

        var now = DateTimeOffset.UtcNow;
        foreach (var notification in open)
        {
            notification.Status = NotificationDeliveryStatus.Acknowledged;
            notification.AcknowledgedAt = now;
            notification.UpdatedAt = now;
        }

        if (open.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        return open.Count;
    }

    /// <summary>Unknown variables are left untouched so a typo stays visible rather than silently disappearing.</summary>
    public static string Render(string text, IReadOnlyDictionary<string, string> variables) =>
        VariablePattern.Replace(text, m => variables.TryGetValue(m.Groups[1].Value, out var value) ? value : m.Value);

    public static IReadOnlyList<string> FindUnknownVariables(string text) =>
        VariablePattern.Matches(text)
            .Select(m => m.Groups[1].Value)
            .Where(name => !NotificationTemplateDefaults.SupportedVariables.Contains(name))
            .Distinct()
            .ToList();

    /// <summary>
    /// "5:35 PM (in 3h 0m)": when the next step is due, in the business time zone, and how long that is from now.
    /// A due time on another day names the day ("tomorrow 9:12 AM", "Mon 2 Dec 9:12 AM").
    /// </summary>
    public static string DescribeCountdown(DateTimeOffset now, DateTimeOffset due, TimeZoneInfo zone)
    {
        var localNow = TimeZoneInfo.ConvertTime(now, zone);
        var localDue = TimeZoneInfo.ConvertTime(due, zone);
        var clock = localDue.ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture);
        var dayDiff = localDue.Date - localNow.Date;
        var when = dayDiff.Days switch
        {
            0 => clock,
            1 => $"tomorrow {clock}",
            _ => $"{localDue.ToString("ddd d MMM", System.Globalization.CultureInfo.InvariantCulture)} {clock}",
        };
        var remaining = due - now;
        var remainingText = remaining.TotalMinutes < 1 ? "under a minute" : FormatElapsed(remaining);
        return $"{when} (in {remainingText})";
    }

    public static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        if (elapsed.TotalDays >= 1) return $"{(int)elapsed.TotalDays}d {elapsed.Hours}h";
        if (elapsed.TotalHours >= 1) return $"{(int)elapsed.TotalHours}h {elapsed.Minutes}m";
        return $"{Math.Max(0, (int)elapsed.TotalMinutes)}m";
    }

    private async Task<Dictionary<string, string>> BuildVariablesAsync(Case targetCase, Guid employeeId, int? reminderCount, CancellationToken cancellationToken)
    {
        var employeeName = await _db.Employees.AsNoTracking()
            .Where(e => e.Id == employeeId)
            .Select(e => e.FullName)
            .FirstOrDefaultAsync(cancellationToken);

        var caseMessageIds = _db.CaseEmails.Where(ce => ce.CaseId == targetCase.Id).Select(ce => ce.EmailMessageId);
        var summary = await _db.EmailClassifications.AsNoTracking()
            .Where(c => caseMessageIds.Contains(c.EmailMessageId) && c.Summary != null)
            .OrderByDescending(c => c.CreatedAt)
            .Select(c => c.Summary)
            .FirstOrDefaultAsync(cancellationToken);

        var count = reminderCount
            ?? await _db.Reminders.CountAsync(r => r.CaseId == targetCase.Id && r.Status == ReminderStatus.Sent, cancellationToken);

        // Customer emails since our last message to them: what the customer is still waiting on.
        var lastAgentAt = targetCase.LastAgentMessageAt ?? targetCase.FirstAgentResponseAt ?? DateTimeOffset.MinValue;
        var customerEmails = await _db.CaseEmails.AsNoTracking()
            .Where(ce => ce.CaseId == targetCase.Id && ce.Role == ConversationRole.Customer)
            .Select(ce => new { ce.EmailMessage.Subject, ce.EmailMessage.ReceivedAt })
            .ToListAsync(cancellationToken);
        var latestSubject = customerEmails.OrderByDescending(e => e.ReceivedAt).Select(e => e.Subject).FirstOrDefault() ?? targetCase.Subject;
        var unanswered = Math.Max(1, customerEmails.Count(e => e.ReceivedAt > lastAgentAt));

        var zone = await SystemSettingsService.GetDefaultTimeZoneAsync(_db, cancellationToken);
        var receivedLocal = TimeZoneInfo.ConvertTime(targetCase.FirstEmailReceivedAt, zone);

        return new Dictionary<string, string>
        {
            ["employee_name"] = employeeName ?? "there",
            ["email_subject"] = targetCase.Subject,
            ["sender_name"] = string.IsNullOrWhiteSpace(targetCase.CustomerDisplayName) ? targetCase.CustomerEmailAddress : targetCase.CustomerDisplayName,
            ["sender_email"] = targetCase.CustomerEmailAddress,
            ["received_at"] = $"{receivedLocal:yyyy-MM-dd HH:mm} ({zone.Id})",
            ["ai_summary"] = summary ?? "(no summary available)",
            ["elapsed_time"] = FormatElapsed(DateTimeOffset.UtcNow - targetCase.FirstEmailReceivedAt),
            ["reminder_count"] = count.ToString(),
            ["case_id"] = targetCase.CaseNumber,
            ["latest_subject"] = latestSubject,
            ["unanswered_count"] = unanswered.ToString(),
        };
    }
}
