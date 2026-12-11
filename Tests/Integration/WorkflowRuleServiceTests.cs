using Tests.Support;
using Backend.Contracts;
using Backend.Database;
using Backend.Services;

namespace Tests.Integration;

/// <summary>
/// Workflow-rule administration: create/update/list with steps written
/// atomically, validation and duplicate names, protected routing rules, and
/// deletion guards for rules referenced by workflow instances.
/// </summary>
[Category("Integration")]
[Category("Database")]
public sealed class WorkflowRuleServiceTests : PostgresFixture
{
    protected override string DatabaseName => "ghe_dotnet_workflow_rules";

    [OneTimeSetUp]
    public Task SeedRoutingRulesAsync() => ResetRulesAsync();

    [TearDown]
    public Task ResetRulesAsync()
    {
        return ExecuteAsync("""
            DELETE FROM "WorkflowInstance";
            DELETE FROM "Declaration";
            DELETE FROM "WorkflowRule";
            INSERT INTO "WorkflowRule" (id, name, condition, priority, "updatedAt")
            VALUES (1, 'Low Value', 'low', 1, now()), (2, 'High Value', 'high', 2, now())
            ON CONFLICT (id) DO NOTHING;
            -- Explicit ids do not advance the identity sequence; later
            -- auto-generated rule ids would collide with 1/2.
            SELECT setval(
                pg_get_serial_sequence('"WorkflowRule"', 'id'),
                (SELECT COALESCE(MAX(id), 0) FROM "WorkflowRule"));
            """);
    }

    private WorkflowRuleService Rules() => new(DataSource);

    private static WorkflowRuleStepDto[] Steps(params (int Order, string Role, string Label)[] steps) =>
        steps.Select(step => new WorkflowRuleStepDto(step.Order, step.Role, step.Label)).ToArray();

    [Test]
    public async Task Create_rule_persists_steps_atomically()
    {
        var created = await Rules().CreateRuleAsync(
            new CreateWorkflowRuleRequest(
                "Special approval", "high", 7,
                Steps((1, "lineManager", "LM"), (2, "hr", "HR"))),
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(created.Name, Is.EqualTo("Special approval"));
            Assert.That(created.Steps, Has.Count.EqualTo(2));
        });
        Assert.That(await CountAsync("""SELECT count(*) FROM "WorkflowRuleStep" WHERE "ruleId" = $1""", created.Id),
            Is.EqualTo(2));
    }

    [Test]
    public async Task Create_rejects_blank_names_and_duplicates()
    {
        var blank = Assert.ThrowsAsync<DomainException>(() => Rules().CreateRuleAsync(
            new CreateWorkflowRuleRequest("  ", "low", 1, Steps((1, "lineManager", "LM"))),
            CancellationToken.None));
        var duplicate = Assert.ThrowsAsync<DomainException>(() => Rules().CreateRuleAsync(
            new CreateWorkflowRuleRequest("Low Value", "low", 1, Steps((1, "lineManager", "LM"))),
            CancellationToken.None));
        Assert.Multiple(() =>
        {
            Assert.That(blank!.StatusCode, Is.EqualTo(400));
            Assert.That(duplicate!.StatusCode, Is.EqualTo(409));
        });
    }

    [Test]
    public async Task Update_rule_replaces_steps()
    {
        var created = await Rules().CreateRuleAsync(
            new CreateWorkflowRuleRequest("Editable", "high", 3, Steps((1, "lineManager", "LM"))),
            CancellationToken.None);

        var updated = await Rules().UpdateRuleAsync(
            created.Id,
            new UpdateWorkflowRuleRequest("Renamed", null, null, Steps((1, "lineManager", "LM"), (2, "hr", "HR"))),
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(updated.Name, Is.EqualTo("Renamed"));
            Assert.That(updated.Steps.Select(step => step.Role), Is.EquivalentTo(new[] { "lineManager", "hr" }));
        });
    }

    [Test]
    public async Task List_returns_rules_with_their_steps()
    {
        var rules = await Rules().ListRulesAsync(CancellationToken.None);
        Assert.That(rules.Select(rule => rule.Id), Is.EquivalentTo(new long[] { 1, 2 }));
    }

    [Test]
    public async Task Delete_refuses_protected_routing_rules()
    {
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Rules().DeleteRuleAsync(1, CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("protected_rule"));
    }

    [Test]
    public async Task Delete_refuses_a_rule_referenced_by_an_instance()
    {
        var created = await Rules().CreateRuleAsync(
            new CreateWorkflowRuleRequest("Referenced", "high", 9, Steps((1, "lineManager", "LM"))),
            CancellationToken.None);
        await ExecuteAsync("""
            INSERT INTO "Declaration" (id, type, value, status, priority, "updatedAt")
            VALUES ('GHE-2026-900001', 'Gift', 100, 'Pending', 'Low', now())
            """);
        await ExecuteAsync("""
            INSERT INTO "WorkflowInstance" ("declarationPk", "ruleId", "updatedAt")
            SELECT "declarationPk", $1, now() FROM "Declaration" WHERE id = 'GHE-2026-900001'
            """, created.Id);

        var error = Assert.ThrowsAsync<DomainException>(() =>
            Rules().DeleteRuleAsync(created.Id, CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("rule_in_use"));
    }

    [Test]
    public async Task Delete_removes_an_unreferenced_rule()
    {
        var created = await Rules().CreateRuleAsync(
            new CreateWorkflowRuleRequest("Disposable", "low", 4, Steps((1, "lineManager", "LM"))),
            CancellationToken.None);
        await Rules().DeleteRuleAsync(created.Id, CancellationToken.None);
        Assert.That(await CountAsync("""SELECT count(*) FROM "WorkflowRule" WHERE id = $1""", created.Id), Is.Zero);
    }
}
