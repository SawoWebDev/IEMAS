using Iemas.Application.Employees;
using Iemas.Application.Employees.Dtos;
using Iemas.Domain.Identity;
using Iemas.Tests.TestSupport;
using Xunit;

namespace Iemas.Tests.Employees;

/// <summary>Only a user with the Supervisor role can be chosen as someone's supervisor, and the role is guarded when it is switched.</summary>
public class SupervisorRoleRulesTests
{
    private static async Task<(TestDbContext Db, EmployeeService Service, Employee Agent, Employee Boss, Employee Plain)> SeedAsync()
    {
        var db = TestDbContext.CreateNew();
        var agent = new Employee { FullName = "James Rafael Boroy", Email = "rafael.boroy@sawo.com" };
        var boss = new Employee { FullName = "Jeremiah Rodriguez", Email = "jeremiah.rodriguez@sawo.com", IsManagement = true };
        var plain = new Employee { FullName = "Ana Alajid", Email = "ana.alajid@sawo.com" };
        db.Employees.AddRange(agent, boss, plain);
        await db.SaveChangesAsync();
        return (db, new EmployeeService(db, new NoOpAuditService()), agent, boss, plain);
    }

    [Fact]
    public async Task Update_RefusesAnAgentAsSupervisor_AndExplainsWhatToDo()
    {
        var (db, service, agent, _, plain) = await SeedAsync();
        using var _db = db;

        var result = await service.UpdateAsync(agent.Id, new UpdateEmployeeRequest(agent.FullName, agent.Email, true, null, plain.Id), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("Ana Alajid is not a Supervisor", result.Error);
        Assert.Contains("Role", result.Error);
    }

    [Fact]
    public async Task Create_RefusesAnAgentAsSupervisor()
    {
        var (db, service, _, _, plain) = await SeedAsync();
        using var _db = db;

        var result = await service.CreateAsync(new CreateEmployeeRequest("May Abasola", "may.abasola@sawo.com", null, plain.Id), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("not a Supervisor", result.Error);
    }

    [Fact]
    public async Task SupervisorRoleUser_CanBeChosen()
    {
        var (db, service, agent, boss, _) = await SeedAsync();
        using var _db = db;

        var result = await service.UpdateAsync(agent.Id, new UpdateEmployeeRequest(agent.FullName, agent.Email, true, null, boss.Id), CancellationToken.None);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(boss.Id, result.Value!.SupervisorEmployeeId);
    }

    [Fact]
    public async Task AnOlderAssignmentToANonSupervisor_StillSaves_WhileItIsUnchanged()
    {
        var (db, service, agent, _, plain) = await SeedAsync();
        using var _db = db;
        agent.SupervisorEmployeeId = plain.Id; // set before the rule existed
        await db.SaveChangesAsync();

        var result = await service.UpdateAsync(agent.Id, new UpdateEmployeeRequest("James R. Boroy", agent.Email, true, null, plain.Id), CancellationToken.None);

        Assert.True(result.Succeeded, result.Error);
    }

    [Fact]
    public async Task SupervisorCannotBecomeAnAgent_WhileSomeoneStillReportsToThem()
    {
        var (db, service, agent, boss, _) = await SeedAsync();
        using var _db = db;
        agent.SupervisorEmployeeId = boss.Id;
        await db.SaveChangesAsync();

        var refused = await service.UpdateAsync(boss.Id, new UpdateEmployeeRequest(boss.FullName, boss.Email, true, null, null, IsManagement: false), CancellationToken.None);
        Assert.False(refused.Succeeded);
        Assert.Contains("James Rafael Boroy", refused.Error);

        agent.SupervisorEmployeeId = null;
        await db.SaveChangesAsync();
        var allowed = await service.UpdateAsync(boss.Id, new UpdateEmployeeRequest(boss.FullName, boss.Email, true, null, null, IsManagement: false), CancellationToken.None);
        Assert.True(allowed.Succeeded, allowed.Error);
    }

    [Fact]
    public async Task AgentCanBecomeASupervisor_Directly()
    {
        var (db, service, _, _, plain) = await SeedAsync();
        using var _db = db;

        var result = await service.UpdateAsync(plain.Id, new UpdateEmployeeRequest(plain.FullName, plain.Email, true, null, null, IsManagement: true), CancellationToken.None);

        Assert.True(result.Succeeded, result.Error);
        Assert.True(result.Value!.IsManagement);
    }
}
