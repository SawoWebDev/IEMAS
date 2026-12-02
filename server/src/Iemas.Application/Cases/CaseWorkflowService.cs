using System.Diagnostics;
using Iemas.Application.Cases.Dtos;
using Iemas.Application.Common;
using Iemas.Application.Common.Interfaces;
using Iemas.Application.Inquiries;
using Iemas.Application.Notifications;
using Iemas.Application.Operations;
using Iemas.Application.Reminders;
using Iemas.Domain.Ai;
using Iemas.Domain.Cases;
using Iemas.Domain.Email;
using Iemas.Domain.Notifications;
using Iemas.Domain.Operations;
using Microsoft.EntityFrameworkCore;

namespace Iemas.Application.Cases;

public record CaseRunResult(int ConsideredCount, int CreatedCount, int UpdatedCount, int ReopenedCount, long DurationMs, List<CaseWorkflowItemDto>? Items = null);

/// <summary>Current number of emails/Cases at each stage of the workflow.</summary>
public record CaseWorkflowOverviewDto(
    int ReceivedLast24Hours,
    int AwaitingAiCheck,
    int NeedsReview,
    int NotWorkLast24Hours,
    int WaitingForCase,
    int ActionRequired,
    int InProgress,
    int WaitingOnCustomer,
    int WaitingInternally,
    int Overdue,
    int Escalated,
    int CompletedLast7Days);

/// <summary>One email and what the Case step did with it (or will do, for "Waiting").</summary>
public record CaseWorkflowItemDto(
    Guid EmailMessageId,
    DateTimeOffset ReceivedAt,
    string FromAddress,
    string Subject,
    string Mailbox,
    string Outcome,
    Guid? CaseId,
    string? CaseNumber,
    string? Detail,
    DateTimeOffset? ProcessedAt = null,
    /// <summary>What AI spent checking this email; no calls means the built-in filter settled it for free.</summary>
    Iemas.Application.AiUsage.AiCostDto? AiCost = null);

/// <summary>
/// Requirements §20 (pipeline: Case Matching/Creation stage, following Phase 4's Classification
/// stage), §32-§41 (Case model, creation, matching, status, reopening), §66 (Case History), Core
/// Principle 9 boundary reaffirmed for this phase: this service consumes the already-persisted
/// <see cref="ImportanceDecision"/> from Phase 4 — it never re-derives relevance or re-runs AI, it
/// only decides Case placement for a decision that was already made.
///
/// §33 — non-relevant email is still stored/classified but never turns into a Case: this service
/// only considers <see cref="EmailProcessingStatus.Processed"/> messages whose classification
/// <see cref="ImportanceDecision"/> is Important. ReviewRequired messages are deliberately left
/// alone here (no Case yet) — Case creation for ReviewRequired is a business decision explicitly
/// not frozen by the requirements; recorded in the tracker rather than silently assumed either way.
/// </summary>
public class CaseWorkflowService
{
    private readonly IAppDbContext _db;
    private readonly CaseMatchingService _matchingService;
    private readonly ReminderSchedulingService _reminderSchedulingService;
    private readonly NotificationService? _notificationService;
    private readonly InquiryConversationService? _conversation;

    public CaseWorkflowService(
        IAppDbContext db,
        CaseMatchingService matchingService,
        ReminderSchedulingService reminderSchedulingService,
        NotificationService? notificationService = null,
        InquiryConversationService? conversation = null)
    {
        _db = db;
        _matchingService = matchingService;
        _reminderSchedulingService = reminderSchedulingService;
        _notificationService = notificationService;
        _conversation = conversation;
    }

    public async Task<CaseRunResult> RunAsync(int batchSize, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();

        // §91 Pause Email Processing — classified messages simply wait; nothing is lost or deleted.
        if (await _db.IsPausedAsync(PauseControl.EmailProcessing, cancellationToken))
        {
            return new CaseRunResult(0, 0, 0, 0, stopwatch.ElapsedMilliseconds);
        }

        // §20 "Scheduled jobs must re-check current state" — the candidate set is read fresh
        // each run; a message picked up by RunAsync always re-validates its own state inside
        // ProcessOneAsync before acting, exactly like EmailIntakeService/EmailClassificationService.
        var candidateIds = await CandidateMessageIds()
            .OrderBy(id => id)
            .Take(batchSize)
            .ToListAsync(cancellationToken);

        // A follow-up can be classified before its inquiry exists (both arrived in the same poll) and so be
        // judged on its own, e.g. "any update?" -> not important. Once the inquiry exists it still belongs to it.
        foreach (var id in await FindUnlinkedConversationMembersAsync(batchSize, cancellationToken))
        {
            if (!candidateIds.Contains(id)) candidateIds.Add(id);
        }

        int created = 0, updated = 0, reopened = 0;
        var outcomes = new Dictionary<Guid, CaseProcessOutcome>();

        foreach (var messageId in candidateIds)
        {
            var outcome = await ProcessOneAsync(messageId, cancellationToken);
            outcomes[messageId] = outcome;
            switch (outcome)
            {
                case CaseProcessOutcome.Created: created++; break;
                case CaseProcessOutcome.Updated: updated++; break;
                case CaseProcessOutcome.Reopened: reopened++; break;
            }
        }

        var items = (await DescribeAsync(candidateIds, cancellationToken))
            .Select(i => i with
            {
                Outcome = outcomes[i.EmailMessageId] switch
                {
                    CaseProcessOutcome.Created => "New Case",
                    CaseProcessOutcome.Updated => "Added to existing Case",
                    CaseProcessOutcome.Reopened => "Reopened Case",
                    _ => "Skipped",
                },
                Detail = outcomes[i.EmailMessageId] == CaseProcessOutcome.Skipped
                    ? "Not turned into a Case (already handled, older than the mailbox cut-off, or sender is ignored)."
                    : i.Detail,
            })
            .ToList();

        stopwatch.Stop();
        return new CaseRunResult(candidateIds.Count, created, updated, reopened, stopwatch.ElapsedMilliseconds, items);
    }

    public async Task<CaseWorkflowOverviewDto> GetOverviewAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var dayAgo = now.AddDays(-1);
        var weekAgo = now.AddDays(-7);

        // By the email's own arrival time, so a mailbox catching up on old mail doesn't inflate "received".
        var received = await _db.EmailMessages.CountAsync(m => m.ReceivedAt >= dayAgo
            && m.ProcessingStatus != EmailProcessingStatus.Historical && m.ProcessingStatus != EmailProcessingStatus.Ignored, cancellationToken);
        var awaitingAi = await _db.EmailMessages.CountAsync(m => m.ProcessingStatus == EmailProcessingStatus.PendingClassification, cancellationToken);
        var needsReview = await _db.EmailMessages.CountAsync(m => m.ProcessingStatus == EmailProcessingStatus.ReviewRequired
            && (m.EmailAccount.ProcessEmailsReceivedAfter == null || m.ReceivedAt >= m.EmailAccount.ProcessEmailsReceivedAfter), cancellationToken);
        var notWork = await _db.EmailClassifications.CountAsync(c => c.Decision == ImportanceDecision.NotImportant && c.ClassifiedAt >= dayAgo, cancellationToken);
        var waitingForCase = await CandidateMessageIds().CountAsync(cancellationToken);

        var byStatus = await _db.Cases.AsNoTracking()
            .GroupBy(c => c.WorkStatus)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);
        int Count(params CaseWorkStatus[] statuses) => byStatus.Where(s => statuses.Contains(s.Status)).Sum(s => s.Count);
        var completed = await _db.Cases.CountAsync(c => c.WorkStatus == CaseWorkStatus.Completed && c.CompletedAt >= weekAgo, cancellationToken);

        return new CaseWorkflowOverviewDto(
            received, awaitingAi, needsReview + Count(CaseWorkStatus.ReviewRequired), notWork, waitingForCase,
            Count(CaseWorkStatus.New, CaseWorkStatus.ActionRequired), Count(CaseWorkStatus.InProgress),
            Count(CaseWorkStatus.WaitingForCustomer), Count(CaseWorkStatus.WaitingForInternal, CaseWorkStatus.WaitingForApproval),
            Count(CaseWorkStatus.Overdue), Count(CaseWorkStatus.Escalated), completed);
    }

    /// <summary>Important email waiting to be placed into a Case — what the next run will process.</summary>
    public async Task<List<CaseWorkflowItemDto>> GetWaitingAsync(int take, CancellationToken cancellationToken)
    {
        var ids = await CandidateMessageIds().Take(Math.Clamp(take, 1, 200)).ToListAsync(cancellationToken);
        var ignored = await IgnoredSenderList.LoadAsync(_db, cancellationToken);
        return (await DescribeAsync(ids, cancellationToken))
            .Where(i => !ignored.Matches(i.FromAddress))
            .Select(i => i with { Outcome = "Waiting", CaseId = null, CaseNumber = null })
            .OrderBy(i => i.ReceivedAt)
            .ToList();
    }

    /// <summary>Emails placed into Cases (by the automatic runs or Run Now), searchable, sortable and paged; newest first by default.</summary>
    public async Task<PagedResult<CaseWorkflowItemDto>> GetRecentAsync(
        int page, int pageSize, string? search, string? sort, bool descending, CancellationToken cancellationToken)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = _db.CaseEmails.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLower();
            query = query.Where(ce => ce.EmailMessage.FromAddress.ToLower().Contains(term)
                || ce.EmailMessage.Subject.ToLower().Contains(term)
                || ce.EmailMessage.EmailAccount.EmailAddress.ToLower().Contains(term)
                || ce.Case.CaseNumber.ToLower().Contains(term));
        }

        query = (sort?.ToLowerInvariant()) switch
        {
            "received" => descending ? query.OrderByDescending(ce => ce.EmailMessage.ReceivedAt) : query.OrderBy(ce => ce.EmailMessage.ReceivedAt),
            "from" => descending ? query.OrderByDescending(ce => ce.EmailMessage.FromAddress) : query.OrderBy(ce => ce.EmailMessage.FromAddress),
            "subject" => descending ? query.OrderByDescending(ce => ce.EmailMessage.Subject) : query.OrderBy(ce => ce.EmailMessage.Subject),
            "mailbox" => descending ? query.OrderByDescending(ce => ce.EmailMessage.EmailAccount.EmailAddress) : query.OrderBy(ce => ce.EmailMessage.EmailAccount.EmailAddress),
            "case" => descending ? query.OrderByDescending(ce => ce.Case.CaseNumber) : query.OrderBy(ce => ce.Case.CaseNumber),
            _ => descending ? query.OrderByDescending(ce => ce.CreatedAt) : query.OrderBy(ce => ce.CreatedAt),
        };

        var total = await query.CountAsync(cancellationToken);
        var rows = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(ce => new
            {
                ce.EmailMessageId, ce.EmailMessage.ReceivedAt, ce.EmailMessage.FromAddress, ce.EmailMessage.Subject,
                Mailbox = ce.EmailMessage.EmailAccount.EmailAddress, ce.CaseId, ce.Case.CaseNumber, ce.MatchSignal, ce.MatchDetail, ce.CreatedAt,
            })
            .ToListAsync(cancellationToken);

        var costs = await Iemas.Application.AiUsage.AiCostLookup.ForEmailsAsync(_db, rows.Select(r => r.EmailMessageId).ToList(), cancellationToken);
        var items = rows.Select(r => new CaseWorkflowItemDto(
            r.EmailMessageId, r.ReceivedAt, r.FromAddress, r.Subject, r.Mailbox,
            r.MatchSignal == CaseMatchSignal.NewCase ? "New Case" : "Added to existing Case",
            r.CaseId, r.CaseNumber,
            r.MatchSignal == CaseMatchSignal.NewCase ? null : $"Matched by {DescribeSignal(r.MatchSignal)}",
            r.CreatedAt,
            costs.GetValueOrDefault(r.EmailMessageId) ?? Iemas.Application.AiUsage.AiCostLookup.Empty)).ToList();
        return PagedResult<CaseWorkflowItemDto>.Create(items, total, page, pageSize);
    }

    /// <summary>How far back a classified-but-unlinked message is still checked for membership of an inquiry's conversation.</summary>
    public static readonly TimeSpan ConversationMemberLookback = TimeSpan.FromDays(7);

    /// <summary>
    /// Inbound messages the Important-only candidate query leaves out (screened as not important, or left
    /// for review) that carry thread headers pointing into an existing inquiry. Supervision only: a message
    /// in an inquiry's conversation is linked whatever its own classification says.
    /// </summary>
    private async Task<List<Guid>> FindUnlinkedConversationMembersAsync(int batchSize, CancellationToken cancellationToken)
    {
        if (_conversation is null || !await _conversation.IsSupervisionEnabledAsync(cancellationToken)) return new List<Guid>();

        // Anchored on the newest email on record (not the wall clock) so a catching-up mailbox is covered too.
        var newest = await _db.EmailMessages.AsNoTracking().Where(m => m.Direction == MessageDirection.Inbound)
            .MaxAsync(m => (DateTimeOffset?)m.ReceivedAt, cancellationToken);
        if (newest is null) return new List<Guid>();
        var since = newest.Value - ConversationMemberLookback;
        var pool = await _db.EmailMessages.AsNoTracking()
            .Where(m => m.Direction == MessageDirection.Inbound
                && (m.ProcessingStatus == EmailProcessingStatus.Processed || m.ProcessingStatus == EmailProcessingStatus.ReviewRequired)
                && m.ReceivedAt >= since
                && (m.ThreadId != null || m.InReplyTo != null || m.References != null)
                && !_db.CaseEmails.Any(ce => ce.EmailMessageId == m.Id)
                && !(m.ProcessingStatus == EmailProcessingStatus.Processed
                    && _db.EmailClassifications.Any(c => c.EmailMessageId == m.Id && c.Decision == ImportanceDecision.Important)))
            .OrderBy(m => m.ReceivedAt)
            .Select(m => new { m.Id, m.EmailAccountId, m.ThreadId, m.InReplyTo, m.References })
            .Take(Math.Clamp(batchSize, 1, 200))
            .ToListAsync(cancellationToken);

        var members = new List<Guid>();
        foreach (var m in pool)
        {
            if (await ConversationThreadMatcher.FindCaseAsync(_db, m.EmailAccountId, m.ThreadId, m.InReplyTo, m.References, cancellationToken) is not null)
                members.Add(m.Id);
        }
        return members;
    }

    private IQueryable<Guid> CandidateMessageIds() =>
        _db.EmailClassifications
            .Where(c => c.Decision == ImportanceDecision.Important)
            .Join(_db.EmailMessages.Where(m => m.ProcessingStatus == EmailProcessingStatus.Processed
                        && (m.EmailAccount.ProcessEmailsReceivedAfter == null || m.ReceivedAt >= m.EmailAccount.ProcessEmailsReceivedAfter)),
                c => c.EmailMessageId, m => m.Id, (c, m) => m.Id)
            .Where(messageId => !_db.CaseEmails.Any(ce => ce.EmailMessageId == messageId));

    private async Task<List<CaseWorkflowItemDto>> DescribeAsync(List<Guid> messageIds, CancellationToken cancellationToken)
    {
        var messages = await _db.EmailMessages.AsNoTracking()
            .Where(m => messageIds.Contains(m.Id))
            .Select(m => new { m.Id, m.ReceivedAt, m.FromAddress, m.Subject, Mailbox = m.EmailAccount.EmailAddress })
            .ToListAsync(cancellationToken);
        var links = await _db.CaseEmails.AsNoTracking()
            .Where(ce => messageIds.Contains(ce.EmailMessageId))
            .Select(ce => new { ce.EmailMessageId, ce.CaseId, ce.Case.CaseNumber, ce.MatchSignal })
            .ToListAsync(cancellationToken);

        var costs = await Iemas.Application.AiUsage.AiCostLookup.ForEmailsAsync(_db, messageIds, cancellationToken);
        return messages.Select(m =>
        {
            var link = links.FirstOrDefault(l => l.EmailMessageId == m.Id);
            return new CaseWorkflowItemDto(m.Id, m.ReceivedAt, m.FromAddress, m.Subject, m.Mailbox, string.Empty,
                link?.CaseId, link?.CaseNumber,
                link is null || link.MatchSignal == CaseMatchSignal.NewCase ? null : $"Matched by {DescribeSignal(link.MatchSignal)}",
                null,
                costs.GetValueOrDefault(m.Id) ?? Iemas.Application.AiUsage.AiCostLookup.Empty);
        }).ToList();
    }

    private static string DescribeSignal(CaseMatchSignal signal) => signal switch
    {
        CaseMatchSignal.ThreadId => "the same email thread",
        CaseMatchSignal.InReplyTo or CaseMatchSignal.References or CaseMatchSignal.MessageIdRelationship => "a reply to an earlier email",
        CaseMatchSignal.ParticipantAndAccountRelationship or CaseMatchSignal.RecentConversationContext => "the same customer and recent conversation",
        CaseMatchSignal.NormalizedSubjectWeakSignal => "a matching subject",
        _ => signal.ToString(),
    };

    public enum CaseProcessOutcome { Created, Updated, Reopened, Skipped }

    /// <summary>
    /// Idempotent per message (§78): a message already linked to a Case (via the unique index on
    /// <see cref="CaseEmail.EmailMessageId"/>) is never linked a second time, even under a
    /// concurrent/overlapping run — the DB unique constraint is the authoritative guard, the
    /// upfront query above is just the cheap pre-filter, same pattern as EmailIntakeService.
    /// </summary>
    public async Task<CaseProcessOutcome> ProcessOneAsync(Guid emailMessageId, CancellationToken cancellationToken)
    {
        if (await _db.CaseEmails.AnyAsync(ce => ce.EmailMessageId == emailMessageId, cancellationToken))
        {
            return CaseProcessOutcome.Skipped;
        }

        var message = await _db.EmailMessages.FirstOrDefaultAsync(m => m.Id == emailMessageId, cancellationToken);
        if (message is null || message.Direction != MessageDirection.Inbound
            || message.ProcessingStatus is not (EmailProcessingStatus.Processed or EmailProcessingStatus.ReviewRequired))
        {
            return CaseProcessOutcome.Skipped;
        }

        // Email from before the mailbox's cut-off is history, even if it was classified before the cut-off was set.
        var cutoff = await _db.EmailAccounts.Where(a => a.Id == message.EmailAccountId).Select(a => a.ProcessEmailsReceivedAfter).FirstOrDefaultAsync(cancellationToken);
        if (cutoff is DateTimeOffset processAfter && message.ReceivedAt < processAfter)
        {
            return CaseProcessOutcome.Skipped;
        }

        // Inquiry supervision (Q3): an ignored or internal sender never starts an inquiry, but a message
        // that belongs to an existing inquiry's conversation stays linked to it.
        var supervised = _conversation is not null && await _conversation.IsSupervisionEnabledAsync(cancellationToken);
        var threadCase = supervised
            ? await ConversationThreadMatcher.FindCaseAsync(_db, message.EmailAccountId, message.ThreadId, message.InReplyTo, message.References, cancellationToken)
            : null;

        if (threadCase is null && (await IgnoredSenderList.LoadAsync(_db, cancellationToken)).Matches(message.FromAddress))
        {
            return CaseProcessOutcome.Skipped;
        }

        var classification = await _db.EmailClassifications.AsNoTracking()
            .FirstOrDefaultAsync(c => c.EmailMessageId == emailMessageId, cancellationToken);
        if (threadCase is null)
        {
            // Outside an existing conversation only a message the screening judged important becomes work.
            if (message.ProcessingStatus != EmailProcessingStatus.Processed
                || classification is null || classification.Decision != ImportanceDecision.Important)
            {
                return CaseProcessOutcome.Skipped;
            }
        }

        // A practice inquiry is sent by IEMAS's own notification mailbox, which would read as internal staff mail.
        // The classification step has already verified it is the genuine practice email, so it plays the customer.
        var isPractice = string.Equals(message.Classification, "Practice", StringComparison.Ordinal);
        var role = supervised && !isPractice ? await _conversation!.InboundRoleAsync(message.FromAddress, cancellationToken) : ConversationRole.Customer;
        var matchResult = await _matchingService.FindMatchingCaseAsync(message, cancellationToken);
        if (threadCase is not null && (matchResult.ExistingCase is null || (matchResult.ExistingCase.Id != threadCase.Id && !IsThreadSignal(matchResult.Signal))))
        {
            // The conversation thread is the strongest evidence there is: never start a second inquiry, or
            // pick one by a weak signal (same subject, same sender), when the headers name the inquiry.
            matchResult = new CaseMatchResult(threadCase, CaseMatchSignal.References, "Same conversation thread");
        }
        if (role == ConversationRole.Internal && (matchResult.ExistingCase is null || !IsThreadSignal(matchResult.Signal)))
        {
            // Internal email only ever joins an inquiry through the conversation thread itself.
            if (threadCase is null) return CaseProcessOutcome.Skipped;
            matchResult = new CaseMatchResult(threadCase, CaseMatchSignal.References, "Same conversation thread");
        }

        var outcome = CaseProcessOutcome.Updated;

        // Captured before this email changes anything: was the customer ALREADY waiting on us when they wrote
        // again? (Supervised: the stage says the agent owes the next step. Otherwise: no verified reply yet.)
        var customerWroteAgainWhileWaiting = matchResult.ExistingCase is { } existingCase
            && role == ConversationRole.Customer
            && existingCase.WorkStatus is not (CaseWorkStatus.Completed or CaseWorkStatus.Cancelled or CaseWorkStatus.Expired)
            && (supervised
                ? InquiryLifecycle.AgentOwesNextStep(existingCase.Stage)
                : existingCase.ReplyStatus != CaseReplyStatus.Replied);

        Case targetCase;
        if (matchResult.ExistingCase is null)
        {
            targetCase = await CreateCaseAsync(message, cancellationToken);
            outcome = CaseProcessOutcome.Created;
            if (supervised) _conversation!.OnCaseCreated(targetCase, message);
        }
        else if (supervised)
        {
            targetCase = matchResult.ExistingCase;
            if (await _conversation!.OnInboundAttachedAsync(targetCase, message, role, cancellationToken))
            {
                outcome = CaseProcessOutcome.Reopened;
            }
            targetCase.UpdatedAt = DateTimeOffset.UtcNow;
            targetCase.LastActivityAt = message.ReceivedAt > targetCase.LastActivityAt ? message.ReceivedAt : targetCase.LastActivityAt;
        }
        else
        {
            targetCase = matchResult.ExistingCase;

            // §36/§49 — a completed Case receiving a clearly related new email reopens; history
            // of the prior completion is preserved (append-only, never overwritten).
            if (targetCase.WorkStatus == CaseWorkStatus.Completed || targetCase.WorkStatus == CaseWorkStatus.Cancelled)
            {
                targetCase.WorkStatus = CaseWorkStatus.ActionRequired;
                targetCase.ReplyStatus = CaseReplyStatus.AwaitingReply;
                targetCase.CompletionReason = null;
                targetCase.CompletionComment = null;
                targetCase.CompletedAt = null;
                targetCase.ReopenCount++;
                targetCase.UpdatedAt = DateTimeOffset.UtcNow;

                _db.CaseEvents.Add(new CaseEvent
                {
                    CaseId = targetCase.Id,
                    EventType = CaseEventType.Reopened,
                    Detail = $"Reopened by new related email (matched via {matchResult.Signal}: {matchResult.Detail}).",
                });
                outcome = CaseProcessOutcome.Reopened;
            }
            else
            {
                // §39 — a new customer message before the employee has replied must not spin up
                // a duplicate reminder cycle; it re-evaluates the existing Case rather than
                // resetting it. WorkStatus only moves back to ActionRequired if the Case was
                // waiting specifically on the customer's own reply — any other active state
                // (e.g. WaitingForInternal, InProgress) is left as-is; a new inbound email does
                // not override internal/approval workflow the way it overrides "we were waiting
                // to hear from the customer."
                if (targetCase.WorkStatus == CaseWorkStatus.WaitingForCustomer)
                {
                    targetCase.WorkStatus = CaseWorkStatus.ActionRequired;
                }
                targetCase.ReplyStatus = CaseReplyStatus.AwaitingReply;
                targetCase.UpdatedAt = DateTimeOffset.UtcNow;
            }

            targetCase.LastActivityAt = message.ReceivedAt > targetCase.LastActivityAt ? message.ReceivedAt : targetCase.LastActivityAt;
        }

        _db.CaseEmails.Add(new CaseEmail
        {
            CaseId = targetCase.Id,
            EmailMessageId = message.Id,
            MatchSignal = matchResult.Signal,
            MatchDetail = matchResult.Detail,
            Role = role,
        });

        message.CaseId = targetCase.Id;

        // §66 — every email is its own "Email Received" step in the Case timeline, at the time it arrived.
        _db.CaseEvents.Add(new CaseEvent
        {
            CaseId = targetCase.Id,
            EventType = CaseEventType.EmailReceived,
            Detail = (role == ConversationRole.Internal ? "Internal email" : "Email") + (outcome == CaseProcessOutcome.Created
                ? $" received from {message.FromAddress}: \"{message.Subject}\"."
                : $" received from {message.FromAddress}: \"{message.Subject}\" (matched to this Case via {matchResult.Signal}: {matchResult.Detail})."),
            OccurredAt = message.ReceivedAt,
        });

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // §78 idempotency — the authoritative guard is the unique index on
            // CaseEmail.EmailMessageId; if a concurrent run already linked this message, this is
            // a genuine race, not a real failure. Detach and treat as already-processed.
            var alreadyLinked = await _db.CaseEmails.AnyAsync(ce => ce.EmailMessageId == emailMessageId, cancellationToken);
            if (!alreadyLinked) throw;
            return CaseProcessOutcome.Skipped;
        }

        // §54 "Initial Notification" — start (or leave alone, if one is already Scheduled) this
        // Case's reminder cycle now that it is/remains in an ActionRequired-eligible state.
        // ScheduleInitialReminderAsync is itself idempotent and re-checks eligibility, so it is
        // safe to call unconditionally here rather than threading extra outcome-specific logic
        // through this method — same "let the specialist service decide" separation used
        // throughout (matching, verification, etc. never re-derived by their callers).
        // With inquiry supervision on, the supervision engine owns every automatic reminder; the
        // older reminder cycle (which stops at the first reply) is not started.
        if (!supervised)
        {
            await _reminderSchedulingService.ScheduleInitialReminderAsync(targetCase.Id, cancellationToken);
        }

        // §72/§109 step 7 "Agent receives notification" — a brand-new Case, or one just reopened
        // by a new related customer email, is exactly the "New Email"/action-required moment §51-52
        // describes. Fires only after the above SaveChangesAsync already committed (§76 ordering);
        // best-effort, never blocks/fails this already-successful Case creation/update.
        // Under supervision a customer follow-up that hands the next step back to the agent is just as
        // much "a new email that needs you" as a new inquiry.
        var followUpNeedsAgent = supervised && outcome == CaseProcessOutcome.Updated && role == ConversationRole.Customer
            && targetCase.Stage == InquiryStage.CustomerFollowUpReceived && targetCase.StageChangedAt == message.ReceivedAt;
        if (_notificationService is not null && targetCase.OwnerEmployeeId is null && role == ConversationRole.Customer)
        {
            // The mailbox got its owner after the inquiry was opened: a customer's follow-up must not go to nobody.
            var accountOwner = await _db.EmailAccounts.AsNoTracking().Where(a => a.Id == targetCase.EmailAccountId)
                .Select(a => a.OwnerEmployeeId).FirstOrDefaultAsync(cancellationToken);
            if (accountOwner is not null)
            {
                targetCase.OwnerEmployeeId = accountOwner;
                await _db.SaveChangesAsync(cancellationToken);
            }
        }

        if ((outcome == CaseProcessOutcome.Created || outcome == CaseProcessOutcome.Reopened || followUpNeedsAgent) && _notificationService is not null)
        {
            await _notificationService.SendForCaseAsync(
                NotificationType.NewEmail, targetCase, AgentPushCommandType.ShowCase, null, cancellationToken, message.Id);
        }
        else if (outcome == CaseProcessOutcome.Updated && customerWroteAgainWhileWaiting && _notificationService is not null
                 && !await RecentlyAlertedWroteAgainAsync(targetCase.Id, cancellationToken))
        {
            // Not a new inquiry, an existing one that still needs a reply - and the customer is chasing it.
            // Distinct alert ("still needs your response") so the agent doesn't mistake it for a new email.
            await _notificationService.SendForCaseAsync(
                NotificationType.CustomerWroteAgain, targetCase, AgentPushCommandType.ShowCase, null, cancellationToken, message.Id);
        }

        return outcome;
    }

    /// <summary>A customer sending several emails in a row gets one "wrote again" alert per this window, not one per email.</summary>
    public static readonly TimeSpan WroteAgainAlertCooldown = TimeSpan.FromMinutes(15);

    private Task<bool> RecentlyAlertedWroteAgainAsync(Guid caseId, CancellationToken cancellationToken)
    {
        var since = DateTimeOffset.UtcNow - WroteAgainAlertCooldown;
        return _db.Notifications.AnyAsync(n => n.CaseId == caseId && n.Type == NotificationType.CustomerWroteAgain && n.CreatedAt >= since, cancellationToken);
    }

    private static bool IsThreadSignal(CaseMatchSignal signal) =>
        signal is CaseMatchSignal.ThreadId or CaseMatchSignal.InReplyTo or CaseMatchSignal.References or CaseMatchSignal.MessageIdRelationship;

    private async Task<Case> CreateCaseAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        var account = await _db.EmailAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == message.EmailAccountId, cancellationToken);

        var newCase = new Case
        {
            CaseNumber = await GenerateNextCaseNumberAsync(cancellationToken),
            EmailAccountId = message.EmailAccountId,
            CustomerEmailAddress = message.FromAddress,
            CustomerDisplayName = message.FromDisplayName,
            OwnerEmployeeId = account?.OwnerEmployeeId,
            Subject = message.Subject,
            NormalizedSubject = CaseMatchingService.NormalizeSubject(message.Subject),
            WorkStatus = CaseWorkStatus.New,
            ReplyStatus = CaseReplyStatus.AwaitingReply,
            NotificationStatus = CaseNotificationStatus.None,
            FirstEmailReceivedAt = message.ReceivedAt,
            LastActivityAt = message.ReceivedAt,
        };

        _db.Cases.Add(newCase);

        _db.CaseEvents.Add(new CaseEvent
        {
            Case = newCase,
            EventType = CaseEventType.Created,
            Detail = $"Created from email \"{message.Subject}\" from {message.FromAddress}.",
        });

        // The mailbox owner is logged as away with someone covering: the new inquiry goes to the cover straight away.
        if (newCase.OwnerEmployeeId is Guid ownerId
            && await Attendance.AbsenceLookup.FindActiveAsync(_db, ownerId, DateTimeOffset.UtcNow, cancellationToken) is { CoverEmployeeId: Guid coverId } away
            && await _db.Employees.AsNoTracking().AnyAsync(e => e.Id == coverId && e.IsActive, cancellationToken))
        {
            newCase.OwnerEmployeeId = coverId;
            _db.CaseEvents.Add(new CaseEvent
            {
                Case = newCase,
                EventType = CaseEventType.Reassigned,
                Detail = $"Assigned to {away.CoverEmployee?.FullName ?? "the cover"} because the mailbox owner is away ({Attendance.AbsenceLookup.Describe(away)}).",
            });
        }

        // New Cases start directly in ActionRequired, not New — §40 lists New as a status but the
        // moment a Case is created from an Important email there is, by definition, unresolved
        // action required; a message that just arrived is never "still not needing attention."
        newCase.WorkStatus = CaseWorkStatus.ActionRequired;
        _db.CaseEvents.Add(new CaseEvent
        {
            Case = newCase,
            EventType = CaseEventType.StatusChanged,
            Detail = "Work status set to ActionRequired on creation.",
        });

        return newCase;
    }

    /// <summary>
    /// Requirements §98 — sequential, human-readable Case Number. Computed from the current max
    /// rather than a DB sequence for simplicity in V1; a genuine collision under concurrent
    /// creation is caught by the CaseNumber unique index and surfaces as a DbUpdateException,
    /// which the caller's retry-on-duplicate handling above does not specifically special-case
    /// (documented as a known limitation — see tracker Assumption Log).
    /// </summary>
    private async Task<string> GenerateNextCaseNumberAsync(CancellationToken cancellationToken)
    {
        // Highest existing number + 1, not "count + 1": a skipped or removed number would otherwise make
        // every new Case ask for one that already exists. Length first, so CASE-1000000 sorts above CASE-999999.
        var highestSaved = await _db.Cases.AsNoTracking()
            .OrderByDescending(c => c.CaseNumber.Length).ThenByDescending(c => c.CaseNumber)
            .Select(c => c.CaseNumber).FirstOrDefaultAsync(cancellationToken);
        var highestPending = _db.Cases.Local.Select(c => c.CaseNumber)
            .OrderByDescending(n => n.Length).ThenByDescending(n => n).FirstOrDefault();

        var highest = new[] { highestSaved, highestPending }.Where(n => n is not null)
            .Select(n => int.TryParse(n!.Replace("CASE-", ""), out var v) ? v : 0).DefaultIfEmpty(0).Max();
        return $"CASE-{(highest + 1):D6}";
    }

    /// <summary>Requirements §48 — completing a Case requires a reason; recorded as a history event, not a destructive edit.</summary>
    public async Task<Result<bool>> CompleteAsync(Guid caseId, CompleteCaseRequest request, CancellationToken cancellationToken)
    {
        // §84 write-boundary input validation — found missing during this session's security
        // re-verification pass (CompletionComment was the one free-text Case field with no
        // InputSanitizer call, unlike every other free-text field this session/edb11cc covered).
        if (!string.IsNullOrEmpty(request.Comment) && Iemas.Application.Common.Security.InputSanitizer.ValidateFreeText("Completion comment", request.Comment) is { } sanitizeError)
        {
            return Result<bool>.Failure(sanitizeError);
        }

        var targetCase = await _db.Cases.FirstOrDefaultAsync(c => c.Id == caseId, cancellationToken);
        if (targetCase is null)
        {
            return Result<bool>.Failure("Case not found.");
        }

        if (targetCase.WorkStatus is CaseWorkStatus.Completed or CaseWorkStatus.Cancelled)
        {
            return Result<bool>.Failure("Case is already completed or cancelled.");
        }

        // The agent's last reply may still be unread in the Sent folder (the scheduled sync runs every few
        // minutes): store it before the inquiry is finalised. Never blocks the completion.
        if (_conversation is not null)
        {
            await _conversation.TrySyncCaseAsync(targetCase.Id, null, cancellationToken);
        }

        targetCase.WorkStatus = CaseWorkStatus.Completed;
        targetCase.CompletionReason = request.Reason;
        targetCase.CompletionComment = request.Comment;
        targetCase.CompletedAt = DateTimeOffset.UtcNow;
        targetCase.UpdatedAt = DateTimeOffset.UtcNow;

        // Inquiry supervision: completing is the agent's confirmation (or a stated closing reason);
        // it ends supervision and its pending reminders.
        if (_conversation is not null)
        {
            await _conversation.OnCompletedAsync(targetCase, request.Reason, targetCase.CompletedAt.Value, cancellationToken);
        }

        _db.CaseEvents.Add(new CaseEvent
        {
            CaseId = targetCase.Id,
            EventType = CaseEventType.Completed,
            Detail = $"Completed. Reason: {request.Reason}.{(string.IsNullOrWhiteSpace(request.Comment) ? "" : $" Comment: {request.Comment}")}",
        });

        await _db.SaveChangesAsync(cancellationToken);
        return Result<bool>.Success(true);
    }
}
