using System.Diagnostics;
using Iemas.Application.Common.Interfaces;
using Iemas.Application.Inquiries;
using Iemas.Application.Escalations.Dtos;
using Iemas.Application.Notifications;
using Iemas.Application.Operations;
using Iemas.Domain.Cases;
using Iemas.Domain.Escalations;
using Iemas.Domain.Identity;
using Iemas.Domain.Notifications;
using Iemas.Domain.Operations;
using Iemas.Domain.Reminders;
using Microsoft.EntityFrameworkCore;

namespace Iemas.Application.Escalations;

/// <summary>
/// Requirements §57-§60, §63, §64 — the Escalation Engine's decision/state layer. This service
/// answers "who/what should be escalated and why," and records that decision durably (§63); it does
/// not send anything. Per the explicit Phase 9 boundary: notification/email *delivery* (§61's
/// literal SMTP send, §62's QUEUED→SENDING→SENT→DELIVERY_CONFIRMED lifecycle against a real
/// provider) is not built here — EscalationEvent's EmailMessageId/DeliveryResult/RetryCount/
/// FailureReason columns exist as pass-through fields a later delivery phase will populate, never
/// written by this service.
///
/// Built entirely on top of already-existing state (Case, Reminder, ReplyVerification's
/// Case.ReplyStatus) — this service creates no Cases, re-derives no reply/match/classification
/// decisions, and never mutates Case.ReplyStatus or Case.OwnerEmployeeId (§64: escalation does not
/// transfer ownership).
/// </summary>
public class EscalationService
{
    private readonly IAppDbContext _db;
    private readonly NotificationService? _notificationService;
    private readonly IEscalationEmailSender? _emailSender;

    public EscalationService(IAppDbContext db, NotificationService? notificationService = null, IEscalationEmailSender? emailSender = null)
    {
        _db = db;
        _notificationService = notificationService;
        _emailSender = emailSender;
    }

    public sealed record SupervisionEscalationResult(EscalationOutcome Outcome, string Detail, bool RetryLater = false);

    /// <summary>
    /// Inquiry supervision (Module 11) - escalates an inquiry the supervision engine found neglected.
    /// Unlike <see cref="EvaluateCaseAsync"/> this is not gated on reminder counts or "a reply was
    /// found": the engine already decided, from the inquiry's stage and timers, that management must
    /// know. Uses the applicable Escalation Policy for recipients; each escalation of the same inquiry
    /// goes one level higher, staying at the top level once reached. Sends the management email
    /// (G10) and tells the agent. Ownership never changes (§64).
    /// </summary>
    public async Task<SupervisionEscalationResult> EscalateForSupervisionAsync(
        Case targetCase, string reason, DateTimeOffset now, CancellationToken cancellationToken,
        Func<DateTimeOffset, DateTimeOffset>? earliestNextLevel = null)
    {
        if (await _db.IsPausedAsync(PauseControl.Escalations, cancellationToken))
        {
            return new SupervisionEscalationResult(EscalationOutcome.Skipped, "Escalations are paused (Emergency Pause).", RetryLater: true);
        }

        if ((await IgnoredSenderList.LoadAsync(_db, cancellationToken)).Matches(targetCase.CustomerEmailAddress))
        {
            await RecordSkipAsync(targetCase.Id, null, null, EscalationSkipReason.SenderIgnored, "The customer is on the Ignored senders list.", cancellationToken);
            return new SupervisionEscalationResult(EscalationOutcome.Skipped, "The customer is on the Ignored senders list.");
        }

        var policy = await ResolvePolicyAsync(_db, targetCase, cancellationToken);
        if (policy is null)
        {
            await RecordSkipAsync(targetCase.Id, null, null, EscalationSkipReason.NoApplicablePolicy, "No enabled Escalation Policy applies to this Case.", cancellationToken);
            return new SupervisionEscalationResult(EscalationOutcome.Skipped, "No enabled Escalation Policy applies, so nobody could be told.");
        }

        // Levels already notified, whatever the policy: a Case never escalates to the same level twice.
        var highest = await _db.EscalationEvents
            .Where(e => e.CaseId == targetCase.Id && e.Outcome == EscalationOutcome.Executed)
            .Select(e => (int?)e.Level).MaxAsync(cancellationToken) ?? 0;
        var levels = await _db.EscalationLevels
            .Include(l => l.SpecificEmployee)
            .Include(l => l.SpecificGroup!).ThenInclude(g => g.Members).ThenInclude(m => m.Employee)
            .Where(l => l.EscalationPolicyId == policy.Id && l.Level <= policy.MaximumLevel)
            .OrderBy(l => l.Level)
            .ToListAsync(cancellationToken);
        if (levels.Count == 0)
        {
            await RecordSkipAsync(targetCase.Id, policy.Id, null, EscalationSkipReason.MaximumLevelReached, "The policy has no escalation levels.", cancellationToken);
            return new SupervisionEscalationResult(EscalationOutcome.Skipped, "The escalation policy has no levels configured.");
        }

        var candidates = levels.Where(l => l.Level > highest).ToList();
        if (candidates.Count == 0)
        {
            var detail = $"Level {highest} is the highest level and management at every level has already been told; a level never escalates twice.";
            await RecordSkipAsync(targetCase.Id, policy.Id, highest, EscalationSkipReason.MaximumLevelReached, detail, cancellationToken);
            return new SupervisionEscalationResult(EscalationOutcome.Skipped, detail);
        }

        // A higher level is only told after the caller's waiting period since the previous level
        // (default policy: one business day). Checked against the recorded escalation, not the Case's
        // counters, so a second supervision run racing the first cannot escalate two levels at once.
        if (earliestNextLevel is not null && highest > 0)
        {
            var previousAt = await _db.EscalationEvents
                .Where(e => e.CaseId == targetCase.Id && e.Outcome == EscalationOutcome.Executed)
                .MaxAsync(e => (DateTimeOffset?)e.OccurredAt, cancellationToken);
            if (previousAt is DateTimeOffset previous && now < earliestNextLevel(previous))
            {
                return new SupervisionEscalationResult(EscalationOutcome.Skipped,
                    $"Level {highest} was notified at {previous:u}; the next level waits until {earliestNextLevel(previous):u}.", RetryLater: true);
            }
        }

        // Recipient fallback: when the next level has nobody to tell (no supervisor set, manager
        // left, empty group) it is recorded as unresolved and the next level up is tried instead.
        EscalationLevel? level = null;
        List<(string Name, string Email)> recipients = new();
        string? firstUnresolved = null;

        // A practice inquiry (first-run training) escalates for real - pop-up, history, email - but the
        // email goes only to the employee themself, marked as practice. Management is never told.
        var practice = Inquiries.PracticeInquiry.IsPractice(targetCase);
        if (practice)
        {
            var wouldReach = await ResolveRecipientListAsync(targetCase, candidates[0], cancellationToken);
            var practiceOwner = targetCase.OwnerEmployeeId is Guid practiceOwnerId
                ? await _db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == practiceOwnerId, cancellationToken)
                : null;
            if (practiceOwner is null || string.IsNullOrWhiteSpace(practiceOwner.Email))
            {
                return new SupervisionEscalationResult(EscalationOutcome.RecipientUnresolved, "Practice inquiry without an owner with an email address.");
            }
            level = candidates[0];
            recipients = new() { (practiceOwner.FullName, practiceOwner.Email) };
            reason = "PRACTICE - in real use this email goes to "
                + (wouldReach.Count > 0 ? string.Join(", ", wouldReach.Select(r => r.Name)) : "your supervisor")
                + ", not to you. " + reason;
        }

        foreach (var candidate in practice ? Enumerable.Empty<EscalationLevel>() : candidates)
        {
            var resolved = await ResolveRecipientListAsync(targetCase, candidate, cancellationToken);
            if (resolved.Count > 0)
            {
                level = candidate;
                recipients = resolved;
                break;
            }
            await RecordEventAsync(targetCase, policy, candidate, EscalationOutcome.RecipientUnresolved, null,
                $"Recipient of type {candidate.RecipientType} could not be resolved. Reason for escalation: {reason}", cancellationToken, trigger: reason);
            firstUnresolved ??= $"Level {candidate.Level} recipient ({candidate.RecipientType}) could not be resolved.";
        }
        if (level is null)
        {
            return new SupervisionEscalationResult(EscalationOutcome.RecipientUnresolved, firstUnresolved ?? "No escalation recipient could be resolved.");
        }

        var display = string.Join("; ", recipients.Select(r => $"{r.Name} <{r.Email}>"));
        var fellBack = firstUnresolved is null ? "" : $" ({firstUnresolved} Fell back to level {level.Level}.)";

        // Claim the level BEFORE sending: the unique (CaseId, Level) index lets exactly one of two
        // concurrent runs record it, so only that run sends. The row stays "Pending" until the send
        // result is known; a crash in between leaves it Pending and the retry pass picks it up.
        var escalationEvent = new EscalationEvent
        {
            CaseId = targetCase.Id,
            EscalationPolicyId = policy.Id,
            Level = level.Level,
            Trigger = reason,
            RecipientType = level.RecipientType,
            RecipientDisplay = display,
            RecipientEmployeeId = level.RecipientType == EscalationRecipientType.SpecificEmployee ? level.SpecificEmployeeId : null,
            Channel = policy.Channel,
            Outcome = EscalationOutcome.Executed,
            Detail = reason,
            DeliveryResult = "Pending",
            LastDeliveryAttemptAt = now,
            OccurredAt = now,
        };
        var claimEvent = new CaseEvent
        {
            CaseId = targetCase.Id,
            EventType = CaseEventType.EscalationEvent,
            OccurredAt = now,
            Detail = $"Escalated to management, level {level.Level} ({level.RecipientType}): {display}. Reason: {reason}{fellBack}",
        };
        _db.EscalationEvents.Add(escalationEvent);
        _db.CaseEvents.Add(claimEvent);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            _db.EscalationEvents.Remove(escalationEvent);
            _db.CaseEvents.Remove(claimEvent);
            var claimedLevel = level.Level;
            var raced = await _db.EscalationEvents.AsNoTracking().AnyAsync(
                e => e.CaseId == targetCase.Id && e.Level == claimedLevel && e.Outcome == EscalationOutcome.Executed, cancellationToken);
            if (!raced) throw;
            return new SupervisionEscalationResult(EscalationOutcome.Skipped, $"Level {claimedLevel} was already escalated by another run.");
        }

        var owner = targetCase.OwnerEmployeeId is Guid ownerId
            ? await _db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == ownerId, cancellationToken)
            : null;
        var delivery = await TrySendAsync(targetCase, owner, level.Level, reason, recipients, now, cancellationToken);
        escalationEvent.DeliveryResult = delivery.Sent ? "Sent" : "Failed";
        escalationEvent.EmailMessageId = delivery.MessageId;
        escalationEvent.FailureReason = delivery.Error;
        _db.CaseEvents.Add(new CaseEvent
        {
            CaseId = targetCase.Id,
            EventType = CaseEventType.EscalationEvent,
            OccurredAt = now,
            Detail = delivery.Sent
                ? "Escalation email sent." + (delivery.Error is null ? "" : $" {delivery.Error}")
                : $"Escalation email NOT sent: {delivery.Error} It will be retried up to {MaxEmailRetries} more time(s).",
        });
        await _db.SaveChangesAsync(cancellationToken);

        if (_notificationService is not null)
        {
            await _notificationService.SendForCaseAsync(NotificationType.Escalation, targetCase, AgentPushCommandType.ShowNotification, null, cancellationToken);

            // The people the escalation email went to also get a view-only pop-up on their PC, when they have the
            // Agent installed (a supervisor installer). A practice inquiry only ever reaches the employee.
            if (!practice && delivery.Sent)
            {
                await AlertSupervisorsAsync(targetCase, owner?.FullName, level.Level, recipients, cancellationToken);
            }
        }

        return new SupervisionEscalationResult(EscalationOutcome.Executed,
            $"Level {level.Level} → {display}" + (delivery.Sent ? "" : $" (email not sent: {delivery.Error})"));
    }

    /// <summary>
    /// Pops the escalation up on each recipient's PC. Never throws and never blocks the escalation: the email is the
    /// record of delivery, the pop-up is an extra.
    /// </summary>
    private async Task AlertSupervisorsAsync(Case targetCase, string? ownerName, int level, IReadOnlyList<(string Name, string Email)> recipients, CancellationToken cancellationToken)
    {
        foreach (var recipient in recipients)
        {
            try
            {
                var email = recipient.Email.Trim().ToLowerInvariant();
                var employeeId = await _db.Employees.AsNoTracking()
                    .Where(e => e.Email.ToLower() == email && e.IsActive)
                    .Select(e => (Guid?)e.Id)
                    .FirstOrDefaultAsync(cancellationToken);
                if (employeeId is Guid id)
                {
                    await _notificationService!.SendEscalationAlertToSupervisorAsync(targetCase, id, ownerName, level, cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The escalation itself already succeeded; a failed extra pop-up must not undo or retry it.
            }
        }
    }

    /// <summary>Retries after the first failed send, at most this many per escalation.</summary>
    public const int MaxEmailRetries = 3;

    /// <summary>Wait before the next retry, by how many retries were already made: 5 min, 15 min, then 60 min. Keeps a down SMTP server from being hit every minute.</summary>
    public static TimeSpan RetryBackoff(int retriesDone) => retriesDone switch
    {
        <= 0 => TimeSpan.FromMinutes(5),
        1 => TimeSpan.FromMinutes(15),
        _ => TimeSpan.FromMinutes(60),
    };

    /// <summary>Composes and sends the management email. Never throws (other than cancellation): a failure is a result.</summary>
    private async Task<OutboundEmailResult> TrySendAsync(
        Case targetCase, Employee? owner, int level, string reason, IReadOnlyList<(string Name, string Email)> recipients, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_emailSender is null) return new OutboundEmailResult(false, null, "No escalation email sender is configured.");
        if (recipients.Count == 0) return new OutboundEmailResult(false, null, "No recipient could be resolved for this level any more.");
        try
        {
            var reminders = await SentReminderTimesAsync(targetCase.Id, cancellationToken);
            var zone = await SystemSettingsService.GetDefaultTimeZoneAsync(_db, cancellationToken);
            var email = EscalationEmailComposer.Compose(
                new EscalationEmailContext(targetCase, owner?.FullName, owner?.Email, level, reason, reminders, zone, now,
                    await SystemSettingsService.GetValueAsync(_db, SystemSettingKeys.OrganizationName, cancellationToken),
                    await SystemSettingsService.GetValueAsync(_db, SystemSettingKeys.CmsBaseUrl, cancellationToken)),
                recipients.Select(r => new EmailRecipient(r.Name, r.Email)).ToList());
            return await _emailSender.SendAsync(email, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new OutboundEmailResult(false, null, $"Sending failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Re-sends escalation emails that failed (or were left Pending by a crash). Bounded: at most
    /// <see cref="MaxEmailRetries"/> retries per escalation, spaced by <see cref="RetryBackoff"/>, so
    /// a failing SMTP server is never retried in a tight loop. Each attempt is claimed first
    /// (RetryCount is a concurrency token), so two runs cannot send the same email twice. Stops for
    /// resolved/closed inquiries: management is no longer told about those.
    /// </summary>
    public async Task<int> RetryFailedEscalationEmailsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_emailSender is null) return 0;
        var pending = await _db.EscalationEvents
            .Where(e => e.Outcome == EscalationOutcome.Executed && (e.DeliveryResult == "Failed" || e.DeliveryResult == "Pending")
                && e.RetryCount < MaxEmailRetries && e.OccurredAt > now.AddDays(-2))
            .OrderBy(e => e.OccurredAt).Take(100).ToListAsync(cancellationToken);
        var due = pending
            .Where(e => now >= (e.LastDeliveryAttemptAt ?? e.OccurredAt) + RetryBackoff(e.RetryCount))
            .Take(20).ToList();

        var resent = 0;
        foreach (var e in due)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var targetCase = await _db.Cases.FirstOrDefaultAsync(c => c.Id == e.CaseId, cancellationToken);
            if (targetCase is null || InquiryLifecycle.IsTerminal(targetCase.Stage)
                || targetCase.WorkStatus is CaseWorkStatus.Completed or CaseWorkStatus.Cancelled)
            {
                e.DeliveryResult = "Cancelled";
                e.FailureReason = targetCase is null ? "Case no longer exists." : "The inquiry was resolved or closed before the email could be delivered.";
                await _db.SaveChangesAsync(cancellationToken);
                continue;
            }

            // Claim this attempt before sending.
            e.RetryCount++;
            e.LastDeliveryAttemptAt = now;
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Another run claimed it (RetryCount changed underneath us): not ours to send.
                continue;
            }

            var level = await _db.EscalationLevels
                .Include(l => l.SpecificEmployee)
                .Include(l => l.SpecificGroup!).ThenInclude(g => g.Members).ThenInclude(m => m.Employee)
                .FirstOrDefaultAsync(l => l.EscalationPolicyId == e.EscalationPolicyId && l.Level == e.Level, cancellationToken);
            var recipients = level is null ? new List<(string Name, string Email)>() : await ResolveRecipientListAsync(targetCase, level, cancellationToken);
            var owner = targetCase.OwnerEmployeeId is Guid ownerId ? await _db.Employees.AsNoTracking().FirstOrDefaultAsync(x => x.Id == ownerId, cancellationToken) : null;

            var result = level is null
                ? new OutboundEmailResult(false, null, "The escalation level no longer exists.")
                : await TrySendAsync(targetCase, owner, e.Level, e.Trigger, recipients, now, cancellationToken);
            if (result.Sent)
            {
                e.DeliveryResult = "Sent";
                e.EmailMessageId = result.MessageId;
                e.FailureReason = result.Error;
                resent++;
            }
            else
            {
                e.DeliveryResult = "Failed";
                e.FailureReason = result.Error;
            }
            await _db.SaveChangesAsync(cancellationToken);
        }
        return resent;
    }

    /// <summary>
    /// One evaluation cycle: every Case that still has an active, reminder-driven cycle is checked
    /// against its applicable Escalation Policy. Re-derives its candidate set fresh every call
    /// (§20 discipline, matching every prior phase's recurring job), safe to run concurrently or
    /// after a restart.
    /// </summary>
    public async Task<EscalationRunResult> RunAsync(int batchSize, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();

        if (await _db.IsPausedAsync(PauseControl.Escalations, cancellationToken))
        {
            return new EscalationRunResult(0, 0, 0, 0, 0, stopwatch.ElapsedMilliseconds);
        }

        // Candidates: Cases with at least one Sent reminder (the Reminder→Escalation trigger
        // requires a reminder count) that are not yet resolved. The recheck inside EvaluateCaseAsync
        // re-validates everything §60 requires from the database, never trusted from this pre-filter.
        var candidateCaseIds = await _db.Reminders
            .Where(r => r.Status == ReminderStatus.Sent)
            .Select(r => r.CaseId)
            .Distinct()
            .Join(_db.Cases.Where(c => c.WorkStatus != CaseWorkStatus.Completed && c.WorkStatus != CaseWorkStatus.Cancelled),
                caseId => caseId, c => c.Id, (caseId, c) => c.Id)
            .OrderBy(id => id)
            .Take(batchSize)
            .ToListAsync(cancellationToken);

        int executed = 0, skipped = 0, recipientUnresolved = 0, failed = 0;

        foreach (var caseId in candidateCaseIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var outcome = await EvaluateCaseAsync(caseId, cancellationToken);
            switch (outcome)
            {
                case EscalationOutcome.Executed: executed++; break;
                case EscalationOutcome.Skipped: skipped++; break;
                case EscalationOutcome.RecipientUnresolved: recipientUnresolved++; break;
                case EscalationOutcome.Failed: failed++; break;
            }
        }

        stopwatch.Stop();
        return new EscalationRunResult(candidateCaseIds.Count, executed, skipped, recipientUnresolved, failed, stopwatch.ElapsedMilliseconds);
    }

    /// <summary>
    /// Evaluates and, if eligible, executes the next escalation level for one Case. Public for
    /// direct unit testing of a single Case's evaluation without a full RunAsync batch, and reused
    /// by TestPolicyAsync's dry-run.
    /// </summary>
    public async Task<EscalationOutcome> EvaluateCaseAsync(Guid caseId, CancellationToken cancellationToken)
    {
        var targetCase = await _db.Cases.FirstOrDefaultAsync(c => c.Id == caseId, cancellationToken);

        // §60.1 Case still exists.
        if (targetCase is null)
        {
            return await RecordSkipAsync(caseId, null, null, EscalationSkipReason.CaseNotFound, "Case not found.", cancellationToken);
        }

        // §60.2/§60.6/§60.7 Case is active / not completed / not cancelled.
        if (targetCase.WorkStatus is CaseWorkStatus.Completed or CaseWorkStatus.Cancelled)
        {
            return await RecordSkipAsync(caseId, null, null, EscalationSkipReason.CaseNotActive, $"Case is {targetCase.WorkStatus}.", cancellationToken);
        }

        // §60.3/§60.4/§60.5 Required work still incomplete / reply still required / no verified
        // reply has resolved the requirement. Phase 6's ReplyVerificationService is the only writer
        // of ReplyStatus — this is read-only here, never re-derived.
        if (targetCase.ReplyStatus == CaseReplyStatus.Replied)
        {
            return await RecordSkipAsync(caseId, null, null, EscalationSkipReason.ReplyVerified,
                "A verified reply has resolved the reply requirement.", cancellationToken);
        }

        if ((await IgnoredSenderList.LoadAsync(_db, cancellationToken)).Matches(targetCase.CustomerEmailAddress))
        {
            return await RecordSkipAsync(caseId, null, null, EscalationSkipReason.SenderIgnored,
                "The customer is on the Ignored senders list.", cancellationToken);
        }

        var policy = await ResolvePolicyAsync(_db, targetCase, cancellationToken);
        if (policy is null)
        {
            return await RecordSkipAsync(caseId, null, null, EscalationSkipReason.NoApplicablePolicy, "No enabled Escalation Policy applies to this Case.", cancellationToken);
        }

        // §60.9 Policy is still enabled — ResolvePolicyAsync only ever returns an enabled policy,
        // but re-asserted here defensively in case a caller reuses a stale policy reference.
        if (!policy.Enabled)
        {
            return await RecordSkipAsync(caseId, policy.Id, null, EscalationSkipReason.PolicyDisabled, "Policy is disabled.", cancellationToken);
        }

        var sentReminderCount = await _db.Reminders.CountAsync(r => r.CaseId == caseId && r.Status == ReminderStatus.Sent, cancellationToken);
        if (sentReminderCount < policy.TriggerReminderCount)
        {
            return await RecordSkipAsync(caseId, policy.Id, null, EscalationSkipReason.ThresholdNotReached,
                $"{sentReminderCount}/{policy.TriggerReminderCount} reminders sent.", cancellationToken);
        }

        if (IsWithinGracePeriod(targetCase, policy))
        {
            return await RecordSkipAsync(caseId, policy.Id, null, EscalationSkipReason.ThresholdNotReached, "Grace period has not yet elapsed.", cancellationToken);
        }

        var executedLevels = await _db.EscalationEvents
            .Where(e => e.CaseId == caseId && e.EscalationPolicyId == policy.Id && e.Outcome == EscalationOutcome.Executed)
            .Select(e => e.Level)
            .ToListAsync(cancellationToken);
        var highestExecuted = executedLevels.Count > 0 ? executedLevels.Max() : 0;

        var nextLevelNumber = highestExecuted + 1;

        // §57/§58 Maximum Level.
        if (nextLevelNumber > policy.MaximumLevel)
        {
            return await RecordSkipAsync(caseId, policy.Id, highestExecuted, EscalationSkipReason.MaximumLevelReached, "Maximum escalation level already reached.", cancellationToken);
        }

        // §60.8 Escalation level has not already executed — guarded above by highestExecuted, and
        // re-confirmed here explicitly against the exact next level as a second, cheap check before
        // any further work (defends against a future refactor accidentally reusing a stale level number).
        var alreadyExecutedThisLevel = await _db.EscalationEvents.AnyAsync(
            e => e.CaseId == caseId && e.EscalationPolicyId == policy.Id && e.Level == nextLevelNumber && e.Outcome == EscalationOutcome.Executed,
            cancellationToken);
        if (alreadyExecutedThisLevel)
        {
            return await RecordSkipAsync(caseId, policy.Id, nextLevelNumber, EscalationSkipReason.LevelAlreadyExecuted, "This level has already executed for this Case.", cancellationToken);
        }

        // §57 Cooldown — since the last executed level for this Case (any policy), not just this one.
        var lastExecutedAt = await _db.EscalationEvents
            .Where(e => e.CaseId == caseId && e.Outcome == EscalationOutcome.Executed)
            .OrderByDescending(e => e.OccurredAt)
            .Select(e => (DateTimeOffset?)e.OccurredAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (lastExecutedAt is DateTimeOffset last && DateTimeOffset.UtcNow - last < policy.Cooldown)
        {
            return await RecordSkipAsync(caseId, policy.Id, nextLevelNumber, EscalationSkipReason.CooldownActive, "Cooldown since the last escalation has not yet elapsed.", cancellationToken);
        }

        var level = await _db.EscalationLevels
            .Include(l => l.SpecificEmployee)
            .Include(l => l.SpecificGroup!).ThenInclude(g => g.Members).ThenInclude(m => m.Employee)
            .FirstOrDefaultAsync(l => l.EscalationPolicyId == policy.Id && l.Level == nextLevelNumber, cancellationToken);
        if (level is null)
        {
            // Configured MaximumLevel exceeds the number of Levels actually defined — treat as
            // "no further level," not a crash.
            return await RecordSkipAsync(caseId, policy.Id, nextLevelNumber, EscalationSkipReason.MaximumLevelReached, "No Level is configured at this number.", cancellationToken);
        }

        if (level.DelayAfterPreviousLevel > TimeSpan.Zero)
        {
            var sinceEligible = lastExecutedAt ?? targetCase.FirstEmailReceivedAt.Add(policy.GracePeriod);
            if (DateTimeOffset.UtcNow - sinceEligible < level.DelayAfterPreviousLevel)
            {
                return await RecordSkipAsync(caseId, policy.Id, nextLevelNumber, EscalationSkipReason.ThresholdNotReached, $"Level {nextLevelNumber}'s own delay has not yet elapsed.", cancellationToken);
            }
        }

        // §60.10 Recipient resolves successfully.
        var recipient = await ResolveRecipientAsync(targetCase, level, cancellationToken);
        if (recipient is null)
        {
            return await RecordEventAsync(targetCase, policy, level, EscalationOutcome.RecipientUnresolved, null,
                $"Recipient of type {level.RecipientType} could not be resolved.", cancellationToken);
        }

        var triggerDetail = $"Reminder threshold {policy.TriggerReminderCount} reached ({sentReminderCount} sent); grace period and level delay elapsed.";
        var outcome = await RecordEventAsync(targetCase, policy, level, EscalationOutcome.Executed, recipient, triggerDetail, cancellationToken, trigger: triggerDetail);

        // §52 — the owning employee is told the Case escalated; ownership itself is unchanged (§64).
        if (outcome == EscalationOutcome.Executed && _notificationService is not null)
        {
            await _notificationService.SendForCaseAsync(
                NotificationType.Escalation, targetCase, AgentPushCommandType.ShowNotification, sentReminderCount, cancellationToken);
        }
        return outcome;
    }

    /// <summary>
    /// Dry-run evaluation for the CMS "Test Policy" (§57) action — runs the same eligibility logic
    /// against a specific Case without recording any EscalationEvent, so an administrator can check
    /// "what would happen" without polluting the audit trail with test data.
    /// </summary>
    public async Task<TestEscalationPolicyResult> TestPolicyAsync(Guid policyId, Guid caseId, CancellationToken cancellationToken)
    {
        var policy = await _db.EscalationPolicies.Include(p => p.Levels).FirstOrDefaultAsync(p => p.Id == policyId, cancellationToken);
        if (policy is null) return new TestEscalationPolicyResult(false, null, null, "Policy not found.");

        var targetCase = await _db.Cases.FirstOrDefaultAsync(c => c.Id == caseId, cancellationToken);
        if (targetCase is null) return new TestEscalationPolicyResult(false, null, null, "Case not found.");

        if (targetCase.WorkStatus is CaseWorkStatus.Completed or CaseWorkStatus.Cancelled)
        {
            return new TestEscalationPolicyResult(false, null, null, $"Case is {targetCase.WorkStatus} — would not escalate.");
        }
        if (targetCase.ReplyStatus == CaseReplyStatus.Replied)
        {
            return new TestEscalationPolicyResult(false, null, null, "Case has a verified reply — would not escalate.");
        }
        if (!policy.Enabled)
        {
            return new TestEscalationPolicyResult(false, null, null, "Policy is disabled.");
        }

        var sentReminderCount = await _db.Reminders.CountAsync(r => r.CaseId == caseId && r.Status == ReminderStatus.Sent, cancellationToken);
        if (sentReminderCount < policy.TriggerReminderCount)
        {
            return new TestEscalationPolicyResult(false, null, null, $"Only {sentReminderCount}/{policy.TriggerReminderCount} reminders sent — threshold not reached.");
        }

        if (IsWithinGracePeriod(targetCase, policy))
        {
            return new TestEscalationPolicyResult(false, null, null, "Grace period has not yet elapsed — would not escalate yet.");
        }

        var level = policy.Levels.OrderBy(l => l.Level).FirstOrDefault();
        if (level is null)
        {
            return new TestEscalationPolicyResult(false, null, null, "Policy has no Levels configured.");
        }

        var recipient = await ResolveRecipientAsync(targetCase, level, cancellationToken);
        return recipient is null
            ? new TestEscalationPolicyResult(false, level.Level, null, $"Level {level.Level} recipient ({level.RecipientType}) could not be resolved.")
            : new TestEscalationPolicyResult(true, level.Level, recipient, $"Would escalate to Level {level.Level}: {recipient}.");
    }

    /// <summary>
    /// §57 Grace Period — shared by <see cref="EvaluateCaseAsync"/> and <see cref="TestPolicyAsync"/> so
    /// the dry-run can never drift from the real evaluation's grace-period check again (see Bug #13).
    /// </summary>
    private static bool IsWithinGracePeriod(Case targetCase, EscalationPolicy policy) =>
        DateTimeOffset.UtcNow - targetCase.FirstEmailReceivedAt < policy.GracePeriod;

    /// <summary>§59 recipients as name/email pairs (for the escalation email). Empty when unresolvable.</summary>
    private async Task<List<(string Name, string Email)>> ResolveRecipientListAsync(Case targetCase, EscalationLevel level, CancellationToken cancellationToken)
    {
        var list = new List<(string Name, string Email)>();
        Guid? ownerId = targetCase.OwnerEmployeeId;
        switch (level.RecipientType)
        {
            case EscalationRecipientType.Employee:
                if (ownerId is Guid o1 && await _db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == o1 && e.IsActive, cancellationToken) is { } owner)
                    list.Add((owner.FullName, owner.Email));
                break;
            case EscalationRecipientType.EmployeeSupervisor:
                if (ownerId is Guid o2 && (await _db.Employees.AsNoTracking().Include(e => e.SupervisorEmployee).FirstOrDefaultAsync(e => e.Id == o2, cancellationToken))?.SupervisorEmployee is { IsActive: true } supervisor)
                    list.Add((supervisor.FullName, supervisor.Email));
                break;
            case EscalationRecipientType.DepartmentManager:
                if (ownerId is Guid o3 && (await _db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == o3, cancellationToken))?.DepartmentId is Guid deptId
                    && (await _db.Departments.AsNoTracking().Include(d => d.ManagerEmployee).FirstOrDefaultAsync(d => d.Id == deptId, cancellationToken))?.ManagerEmployee is { IsActive: true } manager)
                    list.Add((manager.FullName, manager.Email));
                break;
            case EscalationRecipientType.SpecificEmployee:
                if (level.SpecificEmployeeId is Guid empId && (level.SpecificEmployee ?? await _db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == empId, cancellationToken)) is { IsActive: true } specific)
                    list.Add((specific.FullName, specific.Email));
                break;
            case EscalationRecipientType.SpecificGroup:
                if (level.SpecificGroupId is Guid groupId)
                {
                    var group = level.SpecificGroup ?? await _db.EscalationGroups.AsNoTracking().Include(g => g.Members).ThenInclude(m => m.Employee)
                        .FirstOrDefaultAsync(g => g.Id == groupId, cancellationToken);
                    if (group is not null) list.AddRange(group.Members.Where(m => m.Employee.IsActive).Select(m => (m.Employee.FullName, m.Employee.Email)));
                }
                break;
        }
        return list.Where(r => !string.IsNullOrWhiteSpace(r.Email)).ToList();
    }

    /// <summary>§59 — recipient resolution, using organizational data where possible. Returns a display string, or null if unresolvable (§60.10).</summary>
    private async Task<string?> ResolveRecipientAsync(Case targetCase, EscalationLevel level, CancellationToken cancellationToken)
    {
        switch (level.RecipientType)
        {
            case EscalationRecipientType.Employee:
            {
                if (targetCase.OwnerEmployeeId is not Guid ownerId) return null;
                var owner = await _db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == ownerId && e.IsActive, cancellationToken);
                return owner is null ? null : $"{owner.FullName} <{owner.Email}>";
            }
            case EscalationRecipientType.EmployeeSupervisor:
            {
                if (targetCase.OwnerEmployeeId is not Guid ownerId) return null;
                var owner = await _db.Employees.AsNoTracking().Include(e => e.SupervisorEmployee).FirstOrDefaultAsync(e => e.Id == ownerId, cancellationToken);
                var supervisor = owner?.SupervisorEmployee;
                return supervisor is null || !supervisor.IsActive ? null : $"{supervisor.FullName} <{supervisor.Email}>";
            }
            case EscalationRecipientType.DepartmentManager:
            {
                if (targetCase.OwnerEmployeeId is not Guid ownerId) return null;
                var owner = await _db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == ownerId, cancellationToken);
                if (owner?.DepartmentId is not Guid deptId) return null;
                var dept = await _db.Departments.AsNoTracking().Include(d => d.ManagerEmployee).FirstOrDefaultAsync(d => d.Id == deptId, cancellationToken);
                var manager = dept?.ManagerEmployee;
                return manager is null || !manager.IsActive ? null : $"{manager.FullName} <{manager.Email}>";
            }
            case EscalationRecipientType.SpecificEmployee:
            {
                if (level.SpecificEmployeeId is not Guid empId) return null;
                var employee = level.SpecificEmployee ?? await _db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == empId, cancellationToken);
                return employee is null || !employee.IsActive ? null : $"{employee.FullName} <{employee.Email}>";
            }
            case EscalationRecipientType.SpecificGroup:
            {
                if (level.SpecificGroupId is not Guid groupId) return null;
                var group = level.SpecificGroup ?? await _db.EscalationGroups.AsNoTracking()
                    .Include(g => g.Members).ThenInclude(m => m.Employee)
                    .FirstOrDefaultAsync(g => g.Id == groupId, cancellationToken);
                var activeMembers = group?.Members.Where(m => m.Employee.IsActive).ToList();
                if (activeMembers is null || activeMembers.Count == 0) return null;
                return string.Join("; ", activeMembers.Select(m => $"{m.Employee.FullName} <{m.Employee.Email}>"));
            }
            default:
                return null;
        }
    }

    /// <summary>§57 policy resolution — profile-scoped policy takes precedence over the default, same precedent as Phase 8's ReminderPolicy resolution. Category/Priority further narrow a profile-scoped match when the policy specifies them.</summary>
    internal static async Task<EscalationPolicy?> ResolvePolicyAsync(IAppDbContext db, Case targetCase, CancellationToken cancellationToken)
    {
        var caseEmailMessageIds = db.CaseEmails.Where(ce => ce.CaseId == targetCase.Id).Select(ce => ce.EmailMessageId);
        var classification = await db.EmailClassifications.AsNoTracking()
            .Where(c => caseEmailMessageIds.Contains(c.EmailMessageId))
            .Select(c => new { c.ClassificationProfileId, c.Category, c.Priority })
            .FirstOrDefaultAsync(cancellationToken);

        if (classification?.ClassificationProfileId is Guid profileId)
        {
            var scopedCandidates = await db.EscalationPolicies.Include(p => p.Levels)
                .Where(p => p.Enabled && p.ClassificationProfileId == profileId)
                .ToListAsync(cancellationToken);

            var match = scopedCandidates.FirstOrDefault(p =>
                (p.Priority is null || p.Priority == classification.Priority) &&
                (string.IsNullOrWhiteSpace(p.Categories) || MatchesCategory(p.Categories, classification.Category)));
            if (match is not null) return match;
        }

        return await db.EscalationPolicies.Include(p => p.Levels).FirstOrDefaultAsync(p => p.Enabled && p.IsDefault, cancellationToken);
    }

    private static bool MatchesCategory(string categoriesCsv, string? category)
    {
        if (string.IsNullOrWhiteSpace(category)) return false;
        return categoriesCsv.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(c => string.Equals(c, category, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// §60/§89 — a Skipped attempt IS recorded as an EscalationEvent (so "why hasn't this Case
    /// escalated yet" is answerable via the API/CMS), but deliberately does NOT append a CaseEvent
    /// to the Case History timeline. §60's recheck conditions — especially ThresholdNotReached —
    /// recur every single poll for every still-ineligible Case; surfacing each one on the
    /// customer-facing Case History timeline would flood it with noise no investigator wants there
    /// (unlike Reminder's Cancelled rows, each of which represents a real one-time state change).
    /// EscalationEvent rows themselves are cheap and queryable independently via RemindersController's
    /// escalation-events analog, so nothing is actually lost — only kept off the Case History view.
    /// </summary>
    private async Task<EscalationOutcome> RecordSkipAsync(
        Guid caseId, Guid? policyId, int? level, EscalationSkipReason reason, string detail, CancellationToken cancellationToken)
    {
        _db.EscalationEvents.Add(new EscalationEvent
        {
            CaseId = caseId,
            EscalationPolicyId = policyId,
            Level = level ?? 0,
            Trigger = detail,
            Outcome = EscalationOutcome.Skipped,
            SkipReason = reason,
            Detail = detail,
        });

        await _db.SaveChangesAsync(cancellationToken);
        return EscalationOutcome.Skipped;
    }

    private async Task<EscalationOutcome> RecordEventAsync(
        Case targetCase, EscalationPolicy policy, EscalationLevel level, EscalationOutcome outcome, string? recipientDisplay,
        string detail, CancellationToken cancellationToken, string? trigger = null)
    {
        var escalationEvent = new EscalationEvent
        {
            CaseId = targetCase.Id,
            EscalationPolicyId = policy.Id,
            Level = level.Level,
            Trigger = trigger ?? detail,
            RecipientType = level.RecipientType,
            RecipientDisplay = recipientDisplay,
            RecipientEmployeeId = level.RecipientType == EscalationRecipientType.SpecificEmployee ? level.SpecificEmployeeId : null,
            Channel = policy.Channel,
            Outcome = outcome,
            Detail = detail,
        };
        _db.EscalationEvents.Add(escalationEvent);

        // §63 "Every escalation becomes a Case History child event" — appended to the same
        // append-only timeline Phases 5-8 already write to, not a separate escalation-only log.
        _db.CaseEvents.Add(new CaseEvent
        {
            CaseId = targetCase.Id,
            EventType = CaseEventType.EscalationEvent,
            Detail = outcome == EscalationOutcome.Executed
                ? $"Escalated to Level {level.Level} ({level.RecipientType}): {recipientDisplay}."
                : $"Escalation to Level {level.Level} could not resolve a recipient ({level.RecipientType}).",
        });

        // §60.2/§41 — escalation may move a still-outstanding Case's WorkStatus to Escalated so it
        // is visible as such (§40 lists Escalated as a distinct WorkStatus value), but this NEVER
        // touches OwnerEmployeeId (§64) or ReplyStatus (owned exclusively by Phase 6).
        if (outcome == EscalationOutcome.Executed && targetCase.WorkStatus != CaseWorkStatus.Escalated)
        {
            targetCase.WorkStatus = CaseWorkStatus.Escalated;
            targetCase.UpdatedAt = DateTimeOffset.UtcNow;
        }

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // A concurrent run already recorded this exact level — treat as already-handled, same
            // race-handling pattern used throughout (EmailIntakeService, CaseWorkflowService, etc.).
            _db.EscalationEvents.Remove(escalationEvent);
            var raceLevel = level.Level;
            var raced = await _db.EscalationEvents.AsNoTracking().AnyAsync(
                e => e.CaseId == targetCase.Id && e.Level == raceLevel && e.Outcome == EscalationOutcome.Executed,
                cancellationToken);
            if (!raced) throw;
            return EscalationOutcome.Skipped;
        }

        return outcome;
    }

    /// <summary>
    /// When the agent was reminded, for the escalation email's "Previous reminders" line. Overdue
    /// notices are stored as reminders too, but they are not reminders to reply; counting them made
    /// the email say "still unanswered after 2 reminder(s)" next to "Previous reminders: 3".
    /// </summary>
    private Task<List<DateTimeOffset>> SentReminderTimesAsync(Guid caseId, CancellationToken cancellationToken) =>
        _db.Reminders.AsNoTracking()
            .Where(r => r.CaseId == caseId && r.Status == ReminderStatus.Sent && r.ExecutedAtUtc != null
                && r.Trigger != ReminderTrigger.ResolutionOverdue)
            .OrderBy(r => r.ExecutedAtUtc).Select(r => r.ExecutedAtUtc!.Value).ToListAsync(cancellationToken);
}
