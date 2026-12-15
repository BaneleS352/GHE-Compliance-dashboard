using System.Text.Json;
using Backend.Contracts;
using Backend.Controllers;

namespace Tests.Unit;

/// <summary>
/// Serialized response contracts for the shapes the SPA maps directly:
/// Node field names, numeric ids as JSON numbers, and no wrapper where Node
/// has none. These are golden-name fixtures, not end-to-end authorization
/// tests.
/// </summary>
[Category("Unit")]
public sealed class ResponseContractTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Test]
    public void Declaration_detail_payload_is_flattened_with_workflow_steps()
    {
        var declaration = JsonSerializer.Deserialize<DeclarationResponse>(
            """{"id":"GHE-2026-000001","employee":"Nomvula Dlamini","employeeId":1,"status":"Pending","value":1500.50}""",
            Web)!;
        var step = new WorkflowStepDto(
            1, "lineManager", 3, "Sipho Nkosi", "Line Manager Review", "pending",
            null, null, "", null, null, null);

        var payload = DeclarationDetailPayload.Build(
            new DeclarationDetailResponse(declaration, [step]));

        Assert.Multiple(() =>
        {
            Assert.That(payload.ContainsKey("declaration"), Is.False, "Node has no wrapper object");
            Assert.That(payload["id"]!.GetValue<string>(), Is.EqualTo("GHE-2026-000001"));
            Assert.That(payload["employeeId"]!.GetValueKind(), Is.EqualTo(JsonValueKind.Number));
            Assert.That(payload["workflowSteps"], Is.InstanceOf<System.Text.Json.Nodes.JsonArray>());
            Assert.That(payload["workflowSteps"]![0]!["assigneeName"]!.GetValue<string>(), Is.EqualTo("Sipho Nkosi"));
        });
    }

    [Test]
    public void Auth_me_contract_uses_node_field_names_and_numeric_ids()
    {
        var me = new AuthMeResponse(
            1, "Nomvula Dlamini", "nomvula@hb.co.za", "teamMember", true,
            "HB-204478", "Marketing", "Senior Brand Manager", "Sipho Nkosi", 3, 1,
            "HOLLYWOODBETS", "Active", "Permanent", null, null, false, false, false, true);

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(me, Web));
        var keys = document.RootElement.EnumerateObject().Select(property => property.Name).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(keys, Is.EquivalentTo(new[]
            {
                "id", "name", "email", "role", "isActive", "teamMemberNumber", "department",
                "position", "lineManager", "managerId", "organizationId", "staffBranchCode",
                "employmentStatus", "employmentType", "staffProfileSyncedAt",
                "staffTerminationDate", "localAuthEnabled", "passwordEnrollmentRequired", "isAdmin", "isApprover",
            }));
            Assert.That(document.RootElement.GetProperty("id").ValueKind, Is.EqualTo(JsonValueKind.Number));
            Assert.That(document.RootElement.GetProperty("managerId").ValueKind, Is.EqualTo(JsonValueKind.Number));
            Assert.That(document.RootElement.GetProperty("organizationId").ValueKind, Is.EqualTo(JsonValueKind.Number));
            Assert.That(document.RootElement.GetProperty("lineManager").GetString(), Is.EqualTo("Sipho Nkosi"));
            Assert.That(document.RootElement.GetProperty("isApprover").GetBoolean(), Is.True);
        });
    }

    [Test]
    public void Workflow_queue_contract_wraps_items_and_total()
    {
        var declaration = JsonSerializer.Deserialize<DeclarationResponse>(
            """{"id":"GHE-2026-000001","employeeId":1,"status":"Pending"}""", Web)!;
        var step = new WorkflowStepDto(
            1, "lineManager", 3, "Sipho Nkosi", "Line Manager Review", "pending",
            null, null, "", null, null, null);
        var queue = new WorkflowQueueResponse(
            [new WorkflowQueueItemDto(declaration, step)], 1);

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(queue, Web));
        var root = document.RootElement;
        Assert.Multiple(() =>
        {
            Assert.That(root.GetProperty("total").GetInt64(), Is.EqualTo(1));
            Assert.That(root.GetProperty("items")[0].GetProperty("declaration").GetProperty("id").GetString(),
                Is.EqualTo("GHE-2026-000001"));
            Assert.That(root.GetProperty("items")[0].GetProperty("step").GetProperty("label").GetString(),
                Is.EqualTo("Line Manager Review"));
        });
    }
}
