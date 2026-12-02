using System.Globalization;
using Iemas.Application.Common;
using Iemas.Application.Common.Security;
using Iemas.Application.Common.Interfaces;
using Iemas.Application.Inquiries;
using Iemas.Application.Notifications;
using Iemas.Application.Operations;
using Iemas.Domain.Agents;
using Iemas.Domain.Cases;
using Iemas.Domain.Identity;
using Iemas.Domain.Notifications;
using Microsoft.EntityFrameworkCore;

namespace Iemas.Application.Attendance;

public record CreateAbsenceRequest(Guid EmployeeId, DateOnly StartDate, DateOnly EndDate, string? Reason, Guid? CoverEmployeeId);

public record AbsenceDto(
    Guid Id, Guid EmployeeId, string EmployeeName, DateOnly StartDate, DateOnly EndDate, string Reason,
    Guid? CoverEmployeeId, string? CoverName, string? CreatedByEmail, DateTimeOffset CreatedAt,
    /// <summary>Now, Upcoming, Ended or Cancelled.</summary>
    string State);

/// <summary>One person's attendance today, as the Dashboard shows it.</summary>
public record AttendanceTodayDto(
    Guid EmployeeId, string FullName,
    /// <summary>Away, Online, OnLate, NotOnYet, NotExpectedYet, Offline, NoAgent, DayOff.</summary>
    string Status,
    string Detail,
    DateTimeOffset? FirstSeenToday,
    int OpenInquiries,
    Guid? AbsenceId,
    bool SupervisorTold);

public record AttendanceOverviewDto(
    DateOnly Today, bool WorkingDay, string ExpectedBy, bool CheckEnabled,
    List<AttendanceTodayDto> People, List<AbsenceDto> Absences);

/// <summary>
/// Absences and "PC not on" detection. An administrator logs that someone is away from one date to another (also in
/// advance); while it lasts that person is not flagged and, with a cover, their inquiries go to the cover. Separately,
/// on each working day, an agent whose IEMAS Agent has not connected by the expected time is flagged once to their
/// supervisor, so an unplanned absence is noticed early. A PC left switched on overnight counts as present.
/// </summary>
public class AttendanceService
{
    private static readonly AgentLogEventType[] SeenEvents =
        { AgentLogEventType.Connected, AgentLogEventType.Heartbeat, AgentLogEventType.AuthenticationSucceeded, AgentLogEventType.Sync };

    private readonly IAppDbContext _db;
    private readonly NotificationService? _notifications;
    private readonly IEscalationEmailSender? _email;
    private readonly IAuditService? _audit;

    public AttendanceService(IAppDbContext db, NotificationService? notifications = null, IEscalationEmailSender? email = null, IAuditService? audit = null)
    {
        _db = db;
        _notifications = notifications;
        _email = email;
        _audit = audit;
    }

    // ------------------------------------------------------------------ absences

    /// <param name="filedByEmployee">True when the person filed it themselves from the IEMAS Agent on their PC.</param>
    public async Task<Result<AbsenceDto>> CreateAsync(CreateAbsenceRequest request, string? actorEmail, DateTimeOffset now, CancellationToken cancellationToken,
        bool filedByEmployee = false)
    {
        var employee = await _db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == request.EmployeeId, cancellationToken);
        if (employee is null) return Result<AbsenceDto>.Failure("Choose who is away.");
        if (!employee.IsActive) return Result<AbsenceDto>.Failure($"{employee.FullName} is not active.");
        if (request.EndDate < request.StartDate) return Result<AbsenceDto>.Failure("The last day cannot be before the first day.");
        var today = await AbsenceLookup.TodayAsync(_db, now, cancellationToken);
        if (request.EndDate < today) return Result<AbsenceDto>.Failure("That absence is already over. Choose today or a later date.");
        if (request.EndDate.DayNumber - request.StartDate.DayNumber > 366) return Result<AbsenceDto>.Failure("An absence can be at most one year long.");

        var reason = string.IsNullOrWhiteSpace(request.Reason) ? "Leave" : request.Reason.Trim();
        if (reason.Length > 200) return Result<AbsenceDto>.Failure("Keep the reason under 200 characters.");
        if (InputSanitizer.ValidateFreeText("Reason", reason) is { } reasonError) return Result<AbsenceDto>.Failure(reasonError);

        Employee? cover = null;
        if (request.CoverEmployeeId is Guid coverId)
        {
            if (coverId == request.EmployeeId) return Result<AbsenceDto>.Failure("Someone cannot cover for themselves.");
            cover = await _db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == coverId, cancellationToken);
            if (cover is null || !cover.IsActive) return Result<AbsenceDto>.Failure("The person covering must be an active user.");
            if (cover.IsManagement) return Result<AbsenceDto>.Failure($"{cover.FullName} is a Supervisor and does not handle inquiries. Choose an Agent to cover, or leave it empty so the supervisor is told.");
            var coverAway = await _db.EmployeeAbsences.AnyAsync(a => a.EmployeeId == coverId && a.CancelledAt == null
                && a.StartDate <= request.EndDate && a.EndDate >= request.StartDate, cancellationToken);
            if (coverAway) return Result<AbsenceDto>.Failure($"{cover.FullName} is also away during those days. Choose someone else to cover.");
        }

        var overlap = await _db.EmployeeAbsences.AsNoTracking()
            .Where(a => a.EmployeeId == request.EmployeeId && a.CancelledAt == null && a.StartDate <= request.EndDate && a.EndDate >= request.StartDate)
            .FirstOrDefaultAsync(cancellationToken);
        if (overlap is not null)
        {
            return Result<AbsenceDto>.Failure($"{employee.FullName} is already logged as away {Range(overlap.StartDate, overlap.EndDate)}. Cancel that one first, or choose other dates.");
        }

        var absence = new EmployeeAbsence
        {
            EmployeeId = employee.Id,
            StartDate = request.StartDate,
            EndDate = request.EndDate,
            Reason = reason,
            CoverEmployeeId = cover?.Id,
            CreatedByEmail = actorEmail,
        };
        _db.EmployeeAbsences.Add(absence);
        await _db.SaveChangesAsync(cancellationToken);
        if (_audit is not null)
        {
            await _audit.LogAsync("ABSENCE_LOGGED", "EmployeeAbsence", absence.Id.ToString(),
                $"{employee.FullName}: {reason} {Range(absence.StartDate, absence.EndDate)}{(cover is null ? "" : $", covered by {cover.FullName}")}", cancellationToken);
        }

        // An absence that starts today takes effect at once (inquiries move to the cover now, not in a minute).
        if (absence.Covers(today)) await MoveInquiriesToCoversAsync(now, cancellationToken);

        await TellSupervisorAsync(employee, absence, cover?.FullName, filedByEmployee ? "filed a leave" : $"was logged as away by {actorEmail ?? "an administrator"}", cancellationToken);

        return Result<AbsenceDto>.Success(ToDto(absence, employee.FullName, cover?.FullName, today));
    }

    /// <summary>Withdraws an absence, or ends it early when the person is back. Inquiries already moved stay with the cover.</summary>
    public async Task<Result<bool>> CancelAsync(Guid id, string? actorEmail, CancellationToken cancellationToken)
    {
        var absence = await _db.EmployeeAbsences.Include(a => a.Employee).FirstOrDefaultAsync(a => a.Id == id, cancellationToken);
        if (absence is null) return Result<bool>.Failure("Absence not found.");
        if (absence.CancelledAt is not null) return Result<bool>.Failure("This absence was already cancelled.");
        absence.CancelledAt = DateTimeOffset.UtcNow;
        absence.CancelledByEmail = actorEmail;
        absence.UpdatedAt = absence.CancelledAt;
        await _db.SaveChangesAsync(cancellationToken);
        if (_audit is not null)
        {
            await _audit.LogAsync("ABSENCE_CANCELLED", "EmployeeAbsence", id.ToString(),
                $"{absence.Employee.FullName}: {absence.Reason} {Range(absence.StartDate, absence.EndDate)}", cancellationToken);
        }
        return Result<bool>.Success(true);
    }

    // ------------------------------------------------------------------ filed from the Agent

    /// <summary>The employee's own absences that are now or coming up, for the Agent's "File a leave" window.</summary>
    public async Task<List<AbsenceDto>> ListOwnAsync(Guid employeeId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var today = await AbsenceLookup.TodayAsync(_db, now, cancellationToken);
        var list = await _db.EmployeeAbsences.AsNoTracking().Include(a => a.Employee).Include(a => a.CoverEmployee)
            .Where(a => a.EmployeeId == employeeId && a.CancelledAt == null && a.EndDate >= today)
            .OrderBy(a => a.StartDate).Take(50).ToListAsync(cancellationToken);
        return list.Select(a => ToDto(a, a.Employee.FullName, a.CoverEmployee?.FullName, today)).ToList();
    }

    /// <summary>The employee withdraws one of their own absences (or ends it early); their supervisor is told.</summary>
    public async Task<Result<bool>> CancelOwnAsync(Guid employeeId, Guid absenceId, CancellationToken cancellationToken)
    {
        var absence = await _db.EmployeeAbsences.AsNoTracking().Include(a => a.Employee)
            .FirstOrDefaultAsync(a => a.Id == absenceId && a.EmployeeId == employeeId, cancellationToken);
        if (absence is null) return Result<bool>.Failure("That leave was not found.");
        var result = await CancelAsync(absenceId, absence.Employee.Email, cancellationToken);
        if (result.Succeeded) await TellSupervisorAsync(absence.Employee, absence, null, "withdrew a leave", cancellationToken);
        return result;
    }

    /// <summary>
    /// The person's supervisor gets a view-only pop-up (and an email) whenever leave is filed or withdrawn for them,
    /// so they know who is away and who covers, without having to look at the Dashboard.
    /// </summary>
    private async Task TellSupervisorAsync(Employee employee, EmployeeAbsence absence, string? coverName, string what, CancellationToken cancellationToken)
    {
        var supervisor = employee.SupervisorEmployeeId is Guid sid
            ? await _db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == sid && e.IsActive, cancellationToken)
            : null;
        if (supervisor is null) return;

        var withdrawn = what.StartsWith("withdrew", StringComparison.Ordinal);
        var title = withdrawn ? $"Leave withdrawn: {employee.FullName}" : $"Leave filed: {employee.FullName}";
        var message = $"{employee.FullName} {what}: {absence.Reason}, {Range(absence.StartDate, absence.EndDate)}."
            + (withdrawn ? " They are expected in as usual."
                : coverName is not null ? $" {coverName} covers their inquiries meanwhile."
                : " Nobody is covering, so you get a pop-up for each new inquiry for them while they are away.")
            + " Administrators can change it on the CMS Dashboard (Attendance).";

        try
        {
            if (_notifications is not null)
                await _notifications.SendViewOnlyNoticeAsync(supervisor.Id, null, null, NotificationType.UpdateRequested, title, message, cancellationToken);
            if (_email is not null && !string.IsNullOrWhiteSpace(supervisor.Email))
                await _email.SendAsync(new OutboundEmail(new[] { new EmailRecipient(supervisor.FullName, supervisor.Email) },
                    $"[IEMAS] {title}", $"Hello {supervisor.FullName},\n\n{message}\n"), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The leave is saved; a failed notice must not undo it.
        }
    }

    // ------------------------------------------------------------------ overview

    public async Task<AttendanceOverviewDto> GetOverviewAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var calendar = await BusinessCalendar.LoadAsync(_db, cancellationToken);
        var zone = calendar.Zone;
        var localNow = TimeZoneInfo.ConvertTime(now, zone);
        var today = DateOnly.FromDateTime(localNow.Date);
        var workingDay = calendar.IsBusinessDay(today);
        var checkEnabled = await SystemSettingsService.GetBoolAsync(_db, SystemSettingKeys.AttendanceCheckEnabled, cancellationToken);
        var (lateAtUtc, dayStartUtc, dayEndUtc) = await LateThresholdAsync(calendar, today, cancellationToken);
        var midnightUtc = LocalToUtc(today, TimeSpan.Zero, zone);

        var people = await _db.Employees.AsNoTracking().Where(e => e.IsActive && !e.IsManagement)
            .OrderBy(e => e.FullName).Select(e => new { e.Id, e.FullName }).ToListAsync(cancellationToken);
        var ids = people.Select(p => p.Id).ToList();
        var agents = await _db.Agents.AsNoTracking()
            .Where(a => a.EmployeeId != null && ids.Contains(a.EmployeeId.Value) && a.RegistrationStatus == AgentRegistrationStatus.Approved)
            .Select(a => new { a.Id, EmployeeId = a.EmployeeId!.Value, a.ConnectionStatus, a.LastHeartbeatAt, a.LastConnectedAt })
            .ToListAsync(cancellationToken);
        var agentIds = agents.Select(a => a.Id).ToList();
        var firstSeen = await _db.AgentLogs.AsNoTracking()
            .Where(l => agentIds.Contains(l.AgentId) && l.CreatedAt >= midnightUtc && SeenEvents.Contains(l.EventType))
            .GroupBy(l => l.AgentId)
            .Select(g => new { AgentId = g.Key, First = g.Min(l => l.CreatedAt) })
            .ToListAsync(cancellationToken);
        var open = await OpenInquiriesByOwnerAsync(ids, cancellationToken);
        var away = await AbsenceLookup.ActiveOnAsync(_db, today, cancellationToken);
        var alerts = await _db.AttendanceAlerts.AsNoTracking().Where(a => a.Date == today)
            .ToDictionaryAsync(a => a.EmployeeId, cancellationToken);

        var rows = new List<AttendanceTodayDto>();
        foreach (var p in people)
        {
            var mine = agents.Where(a => a.EmployeeId == p.Id).ToList();
            var seen = firstSeen.Where(f => mine.Any(a => a.Id == f.AgentId)).Select(f => (DateTimeOffset?)f.First).Min();
            // A heartbeat today counts as seen even if its log row was trimmed.
            var lastToday = mine.Select(a => a.LastHeartbeatAt ?? a.LastConnectedAt).Where(t => t >= midnightUtc).Max();
            seen ??= lastToday;
            var online = mine.Any(a => a.LastHeartbeatAt is DateTimeOffset hb && now - hb < TimeSpan.FromMinutes(10));
            var openCount = open.GetValueOrDefault(p.Id);
            alerts.TryGetValue(p.Id, out var alert);

            string status, detail;
            if (away.TryGetValue(p.Id, out var absence))
            {
                status = "Away";
                detail = $"{AbsenceLookup.Describe(absence)}" + (absence.CoverEmployee is null ? ". Supervisor is told about new inquiries." : $". Covered by {absence.CoverEmployee.FullName}.");
            }
            else if (mine.Count == 0) { status = "NoAgent"; detail = "IEMAS Agent not installed on their PC."; }
            else if (!workingDay) { status = "DayOff"; detail = "Not a working day."; }
            else if (seen is DateTimeOffset s)
            {
                var at = Clock(s, zone);
                var late = s > lateAtUtc;
                status = late ? "OnLate" : online ? "Online" : "Offline";
                detail = late ? $"PC on late, at {at} (expected by {Clock(lateAtUtc, zone)})."
                    : online ? $"PC on since {at}." : $"PC was on at {at}; not connected now.";
            }
            else if (now < lateAtUtc) { status = "NotExpectedYet"; detail = $"Not on yet. Expected by {Clock(lateAtUtc, zone)}."; }
            else { status = "NotOnYet"; detail = $"PC not on yet (expected by {Clock(lateAtUtc, zone)})."; }

            rows.Add(new AttendanceTodayDto(p.Id, p.FullName, status, detail, seen, openCount, absence?.Id, alert?.SupervisorNotified ?? false));
        }

        return new AttendanceOverviewDto(today, workingDay, Clock(lateAtUtc, zone), checkEnabled, rows, await ListAbsencesAsync(today, cancellationToken));
    }

    private async Task<List<AbsenceDto>> ListAbsencesAsync(DateOnly today, CancellationToken cancellationToken)
    {
        var since = today.AddDays(-14);
        var list = await _db.EmployeeAbsences.AsNoTracking()
            .Include(a => a.Employee).Include(a => a.CoverEmployee)
            .Where(a => a.EndDate >= since)
            .OrderBy(a => a.StartDate).ThenBy(a => a.Employee.FullName)
            .Take(200)
            .ToListAsync(cancellationToken);
        return list.Select(a => ToDto(a, a.Employee.FullName, a.CoverEmployee?.FullName, today)).ToList();
    }

    // ------------------------------------------------------------------ the minute job

    /// <summary>Runs every minute with the supervision job: moves inquiries to covers, then the "PC not on" check.</summary>
    public async Task<List<string>> RunAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var log = new List<string>();
        log.AddRange(await MoveInquiriesToCoversAsync(now, cancellationToken));
        log.AddRange(await CheckPcsNotOnAsync(now, cancellationToken));
        return log;
    }

    /// <summary>Open inquiries of someone away with a cover are reassigned to the cover, who gets a pop-up for each.</summary>
    public async Task<List<string>> MoveInquiriesToCoversAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var log = new List<string>();
        var today = await AbsenceLookup.TodayAsync(_db, now, cancellationToken);
        var covered = (await AbsenceLookup.ActiveOnAsync(_db, today, cancellationToken)).Values
            .Where(a => a.CoverEmployeeId is not null && a.CoverEmployee is { IsActive: true }).ToList();
        foreach (var absence in covered)
        {
            var cases = await _db.Cases
                .Where(c => c.OwnerEmployeeId == absence.EmployeeId
                    && c.Stage != InquiryStage.Resolved && c.Stage != InquiryStage.Closed
                    && c.WorkStatus != CaseWorkStatus.Completed && c.WorkStatus != CaseWorkStatus.Cancelled)
                .Take(200)
                .ToListAsync(cancellationToken);
            if (cases.Count == 0) continue;
            var ownerName = await _db.Employees.AsNoTracking().Where(e => e.Id == absence.EmployeeId).Select(e => e.FullName).FirstAsync(cancellationToken);
            foreach (var c in cases)
            {
                c.OwnerEmployeeId = absence.CoverEmployeeId;
                c.UpdatedAt = now;
                _db.CaseEvents.Add(new CaseEvent
                {
                    CaseId = c.Id,
                    EventType = CaseEventType.Reassigned,
                    OccurredAt = now,
                    Detail = $"Reassigned from {ownerName} to {absence.CoverEmployee!.FullName}, who covers while {ownerName} is away "
                        + $"({AbsenceLookup.Describe(absence)}). Supervision timers continue.",
                });
            }
            await _db.SaveChangesAsync(cancellationToken);
            if (_notifications is not null)
            {
                foreach (var c in cases)
                    await _notifications.SendForCaseAsync(NotificationType.NewEmail, c, AgentPushCommandType.ShowCase, null, cancellationToken);
            }
            log.Add($"{cases.Count} inquiry(ies) of {ownerName} moved to {absence.CoverEmployee!.FullName} (cover)");
        }
        return log;
    }

    /// <summary>Once per working day and person: their Agent has not connected by the expected time, so the supervisor is told.</summary>
    public async Task<List<string>> CheckPcsNotOnAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var log = new List<string>();
        if (!await SystemSettingsService.GetBoolAsync(_db, SystemSettingKeys.AttendanceCheckEnabled, cancellationToken)) return log;

        var calendar = await BusinessCalendar.LoadAsync(_db, cancellationToken);
        var zone = calendar.Zone;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).Date);
        if (!calendar.IsBusinessDay(today)) return log;
        var (lateAtUtc, _, dayEndUtc) = await LateThresholdAsync(calendar, today, cancellationToken);
        if (now < lateAtUtc || now >= dayEndUtc) return log;

        var midnightUtc = LocalToUtc(today, TimeSpan.Zero, zone);
        var away = await AbsenceLookup.ActiveOnAsync(_db, today, cancellationToken);
        var alerted = await _db.AttendanceAlerts.Where(a => a.Date == today).Select(a => a.EmployeeId).ToListAsync(cancellationToken);

        // Agents (not Supervisors) who have the IEMAS Agent installed: only they can be "not on".
        var candidates = await _db.Agents.AsNoTracking()
            .Where(a => a.RegistrationStatus == AgentRegistrationStatus.Approved && a.EmployeeId != null
                && a.Employee!.IsActive && !a.Employee.IsManagement)
            .GroupBy(a => a.EmployeeId!.Value)
            .Select(g => new
            {
                EmployeeId = g.Key,
                LastHeartbeat = g.Max(a => a.LastHeartbeatAt),
                LastConnected = g.Max(a => a.LastConnectedAt),
            })
            .ToListAsync(cancellationToken);

        foreach (var c in candidates)
        {
            if (away.ContainsKey(c.EmployeeId) || alerted.Contains(c.EmployeeId)) continue;
            var lastSeen = new[] { c.LastHeartbeat, c.LastConnected }.Max();
            if (lastSeen is DateTimeOffset seen && seen >= midnightUtc) continue;

            var employee = await _db.Employees.AsNoTracking().Include(e => e.SupervisorEmployee)
                .FirstAsync(e => e.Id == c.EmployeeId, cancellationToken);
            var openCount = (await OpenInquiriesByOwnerAsync(new List<Guid> { c.EmployeeId }, cancellationToken)).GetValueOrDefault(c.EmployeeId);
            var alert = new AttendanceAlert { EmployeeId = c.EmployeeId, Date = today, AlertedAt = now, OpenInquiries = openCount };
            _db.AttendanceAlerts.Add(alert);
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Another run alerted for this person today first.
                if (_db is DbContext context) context.Entry(alert).State = EntityState.Detached;
                continue;
            }

            var expected = Clock(lateAtUtc, zone);
            var lastSeenText = lastSeen is DateTimeOffset ls ? $" Last seen {DayAndClock(ls, zone)}." : "";
            var message = $"{employee.FullName}'s PC is not on yet (IEMAS expected it by {expected}).{lastSeenText} "
                + $"{openCount} open inquir{(openCount == 1 ? "y is" : "ies are")} waiting for them. "
                + "If they are away, log it on the CMS Dashboard (Attendance) so their inquiries are handled.";

            var told = false;
            if (employee.SupervisorEmployee is { IsActive: true } supervisor)
            {
                if (_notifications is not null)
                {
                    var outcome = await _notifications.SendViewOnlyNoticeAsync(supervisor.Id, null, null, NotificationType.Overdue,
                        $"Follow up: {employee.FullName}'s PC is not on", message, cancellationToken);
                    told |= outcome is NotificationSendOutcome.Sent or NotificationSendOutcome.Queued;
                }
                if (_email is not null && !string.IsNullOrWhiteSpace(supervisor.Email))
                {
                    try
                    {
                        var result = await _email.SendAsync(new OutboundEmail(
                            new[] { new EmailRecipient(supervisor.FullName, supervisor.Email) },
                            $"[IEMAS] {employee.FullName}'s PC is not on yet today",
                            $"Hello {supervisor.FullName},\n\n{message}\n\nThis is sent once per day per person. Nothing has been changed in IEMAS.\n"),
                            cancellationToken);
                        told |= result.Sent;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { /* the pop-up and Dashboard still show it */ }
                }
            }
            if (told)
            {
                alert.SupervisorNotified = true;
                await _db.SaveChangesAsync(cancellationToken);
            }
            log.Add($"{employee.FullName}: PC not on by {expected}{(told ? $", {employee.SupervisorEmployee?.FullName} told" : ", no supervisor to tell")}");
        }
        return log;
    }

    // ------------------------------------------------------------------ helpers

    private async Task<(DateTimeOffset LateAt, DateTimeOffset DayStart, DateTimeOffset DayEnd)> LateThresholdAsync(BusinessCalendar calendar, DateOnly day, CancellationToken cancellationToken)
    {
        var minutes = await SystemSettingsService.GetIntAsync(_db, SystemSettingKeys.AttendanceLateAfterMinutes, cancellationToken);
        var (start, end) = calendar.HoursOn(day.DayOfWeek);
        // A policy that does not restrict hours runs 00:00-24:00; then "the working day" is assumed to start at 08:00.
        if (start == TimeSpan.Zero && end >= TimeSpan.FromHours(24)) { start = TimeSpan.FromHours(8); end = TimeSpan.FromHours(17); }
        return (LocalToUtc(day, start + TimeSpan.FromMinutes(minutes), calendar.Zone), LocalToUtc(day, start, calendar.Zone), LocalToUtc(day, end, calendar.Zone));
    }

    private async Task<Dictionary<Guid, int>> OpenInquiriesByOwnerAsync(List<Guid> ownerIds, CancellationToken cancellationToken) =>
        (await _db.Cases.AsNoTracking()
            .Where(c => c.OwnerEmployeeId != null && ownerIds.Contains(c.OwnerEmployeeId.Value)
                && c.Stage != InquiryStage.Resolved && c.Stage != InquiryStage.Closed
                && c.WorkStatus != CaseWorkStatus.Completed && c.WorkStatus != CaseWorkStatus.Cancelled)
            .GroupBy(c => c.OwnerEmployeeId!.Value)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken))
        .ToDictionary(x => x.Key, x => x.Count);

    private static DateTimeOffset LocalToUtc(DateOnly day, TimeSpan time, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue) + time;
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }

    private static string Clock(DateTimeOffset utc, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(utc, zone).ToString("h:mm tt", CultureInfo.InvariantCulture);

    private static string DayAndClock(DateTimeOffset utc, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(utc, zone).ToString("ddd d MMM h:mm tt", CultureInfo.InvariantCulture);

    private static string Range(DateOnly from, DateOnly to) =>
        from == to ? $"on {from.ToString("ddd d MMM", CultureInfo.InvariantCulture)}"
            : $"from {from.ToString("ddd d MMM", CultureInfo.InvariantCulture)} to {to.ToString("ddd d MMM", CultureInfo.InvariantCulture)}";

    private static AbsenceDto ToDto(EmployeeAbsence a, string employeeName, string? coverName, DateOnly today) => new(
        a.Id, a.EmployeeId, employeeName, a.StartDate, a.EndDate, a.Reason, a.CoverEmployeeId, coverName, a.CreatedByEmail, a.CreatedAt,
        a.CancelledAt is not null ? "Cancelled" : a.EndDate < today ? "Ended" : a.StartDate > today ? "Upcoming" : "Now");
}
