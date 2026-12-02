using Iemas.Domain.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Iemas.Infrastructure.Persistence.Configurations;

public class EmployeeConfiguration : IEntityTypeConfiguration<Employee>
{
    public void Configure(EntityTypeBuilder<Employee> builder)
    {
        builder.ToTable("employees");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.FullName).IsRequired().HasMaxLength(200);
        builder.Property(e => e.Email).IsRequired().HasMaxLength(256);
        builder.HasIndex(e => e.Email).IsUnique();

        builder.HasOne(e => e.Department)
            .WithMany(d => d.Employees)
            .HasForeignKey(e => e.DepartmentId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne(e => e.SupervisorEmployee)
            .WithMany()
            .HasForeignKey(e => e.SupervisorEmployeeId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class DepartmentConfiguration : IEntityTypeConfiguration<Department>
{
    public void Configure(EntityTypeBuilder<Department> builder)
    {
        builder.ToTable("departments");
        builder.HasKey(d => d.Id);
        builder.Property(d => d.Name).IsRequired().HasMaxLength(200);
        builder.HasIndex(d => d.Name).IsUnique();

        builder.HasOne(d => d.ManagerEmployee)
            .WithMany()
            .HasForeignKey(d => d.ManagerEmployeeId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class EmployeeAbsenceConfiguration : IEntityTypeConfiguration<EmployeeAbsence>
{
    public void Configure(EntityTypeBuilder<EmployeeAbsence> builder)
    {
        builder.ToTable("employee_absences");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Reason).IsRequired().HasMaxLength(200);
        builder.Property(a => a.CreatedByEmail).HasMaxLength(256);
        builder.Property(a => a.CancelledByEmail).HasMaxLength(256);
        builder.HasIndex(a => new { a.EmployeeId, a.StartDate, a.EndDate });
        builder.HasIndex(a => a.EndDate);

        builder.HasOne(a => a.Employee)
            .WithMany()
            .HasForeignKey(a => a.EmployeeId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(a => a.CoverEmployee)
            .WithMany()
            .HasForeignKey(a => a.CoverEmployeeId)
            .OnDelete(DeleteBehavior.SetNull);
    }
}

public class AttendanceAlertConfiguration : IEntityTypeConfiguration<AttendanceAlert>
{
    public void Configure(EntityTypeBuilder<AttendanceAlert> builder)
    {
        builder.ToTable("attendance_alerts");
        builder.HasKey(a => a.Id);
        // One alert per person per working day: two overlapping runs cannot both alert.
        builder.HasIndex(a => new { a.EmployeeId, a.Date }).IsUnique();

        builder.HasOne(a => a.Employee)
            .WithMany()
            .HasForeignKey(a => a.EmployeeId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
