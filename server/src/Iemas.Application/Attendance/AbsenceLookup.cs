using Iemas.Application.Common.Interfaces;
using Iemas.Application.Inquiries;
using Iemas.Domain.Identity;
using Microsoft.EntityFrameworkCore;

namespace Iemas.Application.Attendance;

/// <summary>Who is away on a given day. "Today" is the date in the business time zone (the default Reminder Policy's).</summary>
public static class AbsenceLookup
{
    public static async Task<DateOnly> TodayAsync(IAppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var calendar = await BusinessCalendar.LoadAsync(db, cancellationToken);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, calendar.Zone).Date);
    }

    /// <summary>The absence that applies to this employee on the day of <paramref name="now"/>, or null when they are in.</summary>
    public static async Task<EmployeeAbsence?> FindActiveAsync(IAppDbContext db, Guid employeeId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var today = await TodayAsync(db, now, cancellationToken);
        return await db.EmployeeAbsences.AsNoTracking()
            .Include(a => a.CoverEmployee)
            .Where(a => a.EmployeeId == employeeId && a.CancelledAt == null && a.StartDate <= today && a.EndDate >= today)
            .OrderBy(a => a.StartDate)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>Every absence that applies on <paramref name="day"/>, by employee.</summary>
    public static async Task<Dictionary<Guid, EmployeeAbsence>> ActiveOnAsync(IAppDbContext db, DateOnly day, CancellationToken cancellationToken)
    {
        var list = await db.EmployeeAbsences.AsNoTracking()
            .Include(a => a.CoverEmployee)
            .Where(a => a.CancelledAt == null && a.StartDate <= day && a.EndDate >= day)
            .OrderBy(a => a.StartDate)
            .ToListAsync(cancellationToken);
        return list.GroupBy(a => a.EmployeeId).ToDictionary(g => g.Key, g => g.First());
    }

    /// <summary>"Leave until Fri 5 Dec" - the short description used in pop-ups, emails and case history.</summary>
    public static string Describe(EmployeeAbsence absence) =>
        $"{(string.IsNullOrWhiteSpace(absence.Reason) ? "Away" : absence.Reason)} until {absence.EndDate.ToString("ddd d MMM", System.Globalization.CultureInfo.InvariantCulture)}";
}
