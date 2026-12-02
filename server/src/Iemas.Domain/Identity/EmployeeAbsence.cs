using Iemas.Domain.Common;

namespace Iemas.Domain.Identity;

/// <summary>
/// A planned or same-day absence: the employee is away from <see cref="StartDate"/> to <see cref="EndDate"/>
/// (both inclusive, dates in the business time zone). Logged by an administrator, also in advance.
/// While it lasts the employee gets no reminder pop-ups, their supervisor is told about new inquiries, and,
/// when a <see cref="CoverEmployeeId"/> is set, their open and new inquiries go to that person instead.
/// </summary>
public class EmployeeAbsence : Entity
{
    public Guid EmployeeId { get; set; }
    public Employee Employee { get; set; } = null!;

    public DateOnly StartDate { get; set; }
    public DateOnly EndDate { get; set; }

    /// <summary>Leave, Sick, Training, Out of office, ... Free text, shown on the Dashboard.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>Who handles this person's inquiries while they are away. Null: the supervisor is told instead.</summary>
    public Guid? CoverEmployeeId { get; set; }
    public Employee? CoverEmployee { get; set; }

    public string? CreatedByEmail { get; set; }

    /// <summary>Set when the absence was withdrawn or ended early. A cancelled absence no longer applies.</summary>
    public DateTimeOffset? CancelledAt { get; set; }
    public string? CancelledByEmail { get; set; }

    public bool Covers(DateOnly date) => CancelledAt is null && StartDate <= date && date <= EndDate;
}

/// <summary>
/// "Not at the PC yet": recorded once per employee and working day, when their IEMAS Agent had not connected
/// by the expected time. The supervisor is told once; the Dashboard shows it for the day.
/// </summary>
public class AttendanceAlert : Entity
{
    public Guid EmployeeId { get; set; }
    public Employee Employee { get; set; } = null!;

    /// <summary>The working day, in the business time zone.</summary>
    public DateOnly Date { get; set; }

    public DateTimeOffset AlertedAt { get; set; }

    /// <summary>Open inquiries the employee had when the alert went out (what is waiting for them).</summary>
    public int OpenInquiries { get; set; }

    /// <summary>Whether a supervisor was told (pop-up and/or email).</summary>
    public bool SupervisorNotified { get; set; }
}
