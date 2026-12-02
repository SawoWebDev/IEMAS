using Iemas.Application.Attendance;
using Iemas.Application.Common.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Iemas.Api.Controllers;

/// <summary>
/// Dashboard "Attendance": who is in, late, not at the PC yet or away today, and the absences logged by administrators
/// (today or in advance). Supervisors may look; only administrators log or cancel absences.
/// </summary>
[ApiController]
[Route("api/v1/attendance")]
[Authorize(Policy = "RequireSupervisorOrAbove")]
public class AttendanceController : ControllerBase
{
    private readonly AttendanceService _attendance;
    private readonly ICurrentUserService _currentUser;

    public AttendanceController(AttendanceService attendance, ICurrentUserService currentUser)
    {
        _attendance = attendance;
        _currentUser = currentUser;
    }

    [HttpGet("today")]
    public async Task<ActionResult<AttendanceOverviewDto>> Today(CancellationToken cancellationToken) =>
        Ok(await _attendance.GetOverviewAsync(DateTimeOffset.UtcNow, cancellationToken));

    [Authorize(Policy = "RequireAdministrator")]
    [HttpPost("absences")]
    public async Task<ActionResult<AbsenceDto>> Create([FromBody] CreateAbsenceRequest request, CancellationToken cancellationToken)
    {
        var result = await _attendance.CreateAsync(request, _currentUser.Email, DateTimeOffset.UtcNow, cancellationToken);
        return result.Succeeded ? Ok(result.Value) : BadRequest(new { message = result.Error });
    }

    [Authorize(Policy = "RequireAdministrator")]
    [HttpPost("absences/{id:guid}/cancel")]
    public async Task<IActionResult> Cancel(Guid id, CancellationToken cancellationToken)
    {
        var result = await _attendance.CancelAsync(id, _currentUser.Email, cancellationToken);
        return result.Succeeded ? NoContent() : BadRequest(new { message = result.Error });
    }
}
