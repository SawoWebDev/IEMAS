using Iemas.Application.Agents;
using Iemas.Application.Agents.Dtos;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Iemas.Api.Controllers;

/// <summary>
/// Requirements §46 (Employee Actions), §47 (Employee Comments), §73 (Agent-to-Server Actions),
/// §75 (Synchronization) as REST fallbacks alongside the SignalR hub (§76 — SignalR is a
/// transport, not the only path; a REST fallback means an action isn't lost if the socket is
/// briefly down, matching §77 "the Agent should be able to rebuild its current UI from a fresh
/// server synchronization" including via a plain HTTP call).
///
/// Every action is scoped to the authenticated Agent's own Agent ID / Employee ID from its JWT
/// claims — never trusted from the request body (§73 "Server must validate that the Agent is
/// authorized for the Employee and Case").
/// </summary>
[ApiController]
[Route("api/v1/agent")]
[Authorize(Policy = "RequireAgent")]
public class AgentOperationsController : ControllerBase
{
    private readonly AgentSyncService _syncService;
    private readonly AgentCaseActionService _actionService;

    private readonly Iemas.Application.Inquiries.ConversationSyncService _conversationSync;
    private readonly Iemas.Application.Inquiries.PracticeInquiryService _practice;

    private readonly Iemas.Api.Services.AgentReleaseLocator _release;
    private readonly Iemas.Application.Common.Interfaces.IAppDbContext _db;

    public AgentOperationsController(AgentSyncService syncService, AgentCaseActionService actionService,
        Iemas.Application.Inquiries.ConversationSyncService conversationSync, Iemas.Application.Inquiries.PracticeInquiryService practice,
        Iemas.Api.Services.AgentReleaseLocator release, Iemas.Application.Common.Interfaces.IAppDbContext db)
    {
        _syncService = syncService;
        _actionService = actionService;
        _conversationSync = conversationSync;
        _practice = practice;
        _release = release;
        _db = db;
    }

    /// <summary>The newest published Agent, when this server lets PCs update themselves. The Agent compares the version with its own.</summary>
    [HttpGet("update-info")]
    public async Task<ActionResult<AgentUpdateInfoDto>> UpdateInfo(CancellationToken cancellationToken)
    {
        var enabled = await Iemas.Application.Operations.SystemSettingsService.GetBoolAsync(_db, Iemas.Application.Operations.SystemSettingKeys.AgentAutoUpdate, cancellationToken);
        var current = enabled ? _release.Current() : null;
        return Ok(current is null
            ? new AgentUpdateInfoDto(false, null, null, null)
            : new AgentUpdateInfoDto(true, current.Version, current.Sha256, current.SizeBytes));
    }

    /// <summary>The published Agent exe. Sent only while automatic updates are on.</summary>
    [HttpGet("update-download")]
    public async Task<IActionResult> UpdateDownload(CancellationToken cancellationToken)
    {
        var enabled = await Iemas.Application.Operations.SystemSettingsService.GetBoolAsync(_db, Iemas.Application.Operations.SystemSettingKeys.AgentAutoUpdate, cancellationToken);
        var current = enabled ? _release.Current() : null;
        if (current is null) return NotFound(new { message = "No update is published." });
        return PhysicalFile(current.ExePath, "application/octet-stream", "IemasAgent.exe");
    }

    /// <summary>The employee's own working hours and supervision times, for the Agent's welcome tour.</summary>
    [HttpGet("working-rules")]
    public async Task<ActionResult<Iemas.Application.Inquiries.WorkingRulesDto>> WorkingRules(CancellationToken cancellationToken) =>
        Ok(await _practice.GetWorkingRulesAsync(EmployeeId, cancellationToken));

    /// <summary>The employee's own leaves that are now or coming up ("File a leave" in the Agent's tray menu).</summary>
    [HttpGet("leaves")]
    public async Task<ActionResult<List<Iemas.Application.Attendance.AbsenceDto>>> MyLeaves(
        [FromServices] Iemas.Application.Attendance.AttendanceService attendance, CancellationToken cancellationToken) =>
        Ok(await attendance.ListOwnAsync(EmployeeId, DateTimeOffset.UtcNow, cancellationToken));

    /// <summary>The employee files a leave from their PC. It applies as filed; their supervisor gets a pop-up and an email.</summary>
    [HttpPost("leaves")]
    public async Task<ActionResult<Iemas.Application.Attendance.AbsenceDto>> FileLeave(
        [FromBody] FileLeaveRequest request, [FromServices] Iemas.Application.Attendance.AttendanceService attendance, CancellationToken cancellationToken)
    {
        var email = await _db.Employees.Where(e => e.Id == EmployeeId).Select(e => e.Email).FirstOrDefaultAsync(cancellationToken);
        var result = await attendance.CreateAsync(
            new Iemas.Application.Attendance.CreateAbsenceRequest(EmployeeId, request.StartDate, request.EndDate, request.Reason, null),
            email, DateTimeOffset.UtcNow, cancellationToken, filedByEmployee: true);
        return result.Succeeded ? Ok(result.Value) : BadRequest(new { message = result.Error });
    }

    /// <summary>The employee withdraws one of their own leaves (or ends it early when back).</summary>
    [HttpPost("leaves/{id:guid}/cancel")]
    public async Task<IActionResult> CancelLeave(Guid id, [FromServices] Iemas.Application.Attendance.AttendanceService attendance, CancellationToken cancellationToken)
    {
        var result = await attendance.CancelOwnAsync(EmployeeId, id, cancellationToken);
        return result.Succeeded ? NoContent() : BadRequest(new { message = result.Error });
    }

    /// <summary>"Send me a practice inquiry" in the Agent's welcome tour: a sample customer email to this employee's own mailbox.</summary>
    [HttpPost("practice-inquiry")]
    public async Task<ActionResult<Iemas.Application.Inquiries.PracticeInquiryResult>> SendPracticeInquiry(CancellationToken cancellationToken)
    {
        var result = await _practice.SendAsync(EmployeeId, $"the employee's Agent ({AgentId})", cancellationToken);
        return result.Succeeded ? Ok(result.Value) : BadRequest(new { message = result.Error });
    }

    /// <summary>
    /// The employee's replies read from Outlook's Sent Items by the Agent (for mailboxes Outlook uses as POP,
    /// whose sent mail never reaches the server). Attached only to this employee's own open inquiries.
    /// </summary>
    [HttpPost("sent-messages")]
    public async Task<ActionResult<AgentSentMessagesResult>> ReportSentMessages([FromBody] AgentSentMessagesRequest request, CancellationToken cancellationToken)
    {
        var messages = (request.Messages ?? new()).Take(100)
            .Where(m => !string.IsNullOrWhiteSpace(m.EntryId) && !string.IsNullOrWhiteSpace(m.From) && m.To is { Count: > 0 })
            .Select(m => m.ToProviderMessage())
            .ToList();
        var (agent, internalCount) = await _conversationSync.IngestFromAgentAsync(EmployeeId, messages, cancellationToken);
        return Ok(new AgentSentMessagesResult(messages.Count, agent, internalCount));
    }

    private Guid AgentId => Guid.Parse(User.FindFirst("agent_id")!.Value);
    private Guid EmployeeId => Guid.Parse(User.FindFirst("employee_id")!.Value);

    [HttpGet("sync")]
    public async Task<ActionResult<AgentSyncResponse>> Sync(CancellationToken cancellationToken)
    {
        var result = await _syncService.SyncAsync(AgentId, EmployeeId, cancellationToken);
        return result is null ? NotFound() : Ok(result);
    }

    [HttpPost("heartbeat")]
    public async Task<IActionResult> Heartbeat([FromBody] HeartbeatRequest request, CancellationToken cancellationToken)
    {
        var ok = await _syncService.RecordHeartbeatAsync(AgentId, request, cancellationToken);
        return ok ? NoContent() : NotFound();
    }

    [HttpPost("errors")]
    public async Task<IActionResult> ReportError([FromBody] string detail, CancellationToken cancellationToken)
    {
        await _syncService.RecordErrorAsync(AgentId, detail, cancellationToken);
        return NoContent();
    }

    [HttpPost("case-actions")]
    public async Task<ActionResult<CaseActionResultDto>> SubmitCaseAction([FromBody] SubmitCaseActionRequest request, CancellationToken cancellationToken)
    {
        var result = await _actionService.SubmitActionAsync(AgentId, EmployeeId, request, cancellationToken);
        return result.Succeeded ? Ok(result.Value) : BadRequest(new { message = result.Error });
    }

    [HttpPost("case-comments")]
    public async Task<IActionResult> SubmitCaseComment([FromBody] SubmitCaseCommentRequest request, CancellationToken cancellationToken)
    {
        var result = await _actionService.SubmitCommentAsync(AgentId, EmployeeId, request, cancellationToken);
        return result.Succeeded ? NoContent() : BadRequest(new { message = result.Error });
    }

    /// <summary>§48/§46 MARK_COMPLETED — the Agent-reachable counterpart to CasesController's admin-only /complete; requires a reason, ownership-checked against this Agent's own Employee.</summary>
    [HttpPost("cases/{id:guid}/complete")]
    public async Task<IActionResult> CompleteCase(Guid id, [FromBody] CompleteCaseActionRequest request, CancellationToken cancellationToken)
    {
        var result = await _actionService.CompleteCaseAsync(AgentId, EmployeeId, id, request.Reason, request.Comment, cancellationToken);
        if (!result.Succeeded)
        {
            return result.Error == "Case not found." ? NotFound(new { message = result.Error }) : BadRequest(new { message = result.Error });
        }

        return NoContent();
    }
}

public record AgentUpdateInfoDto(bool Available, string? Version, string? Sha256, long? SizeBytes);

/// <summary>A leave filed by the employee from the IEMAS Agent on their PC (dates in the business time zone, both inclusive).</summary>
public record FileLeaveRequest(DateOnly StartDate, DateOnly EndDate, string? Reason);
