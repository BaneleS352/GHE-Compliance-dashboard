using System.Text.Json.Nodes;
using Backend.Contracts;
using Backend.Database;
using Backend.Security;
using Backend.Services;
using Microsoft.AspNetCore.Mvc;

namespace Backend.Controllers;

/// <summary>Port of <c>routes/declarations.ts</c> HTTP surface. Controllers
/// bind HTTP and delegate to <see cref="DeclarationService"/>; all scope and
/// lifecycle checks live in the service under the declaration row lock.</summary>
[ApiController]
[Route("api/declarations")]
public sealed class DeclarationsController(
    DeclarationService declarations,
    ICurrentUserContext currentUser) : ControllerBase
{
    private static readonly string[] ValidStatuses =
    [
        "Draft", "Pending", "Approved", "Declined", "Escalated", "Returned",
    ];

    [HttpGet("stats")]
    public async Task<ActionResult<DeclarationStatsResponse>> GetStats(CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        return Ok(await declarations.GetStatsAsync(user, cancellationToken));
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<DeclarationResponse>>> List(
        [FromQuery] string? status,
        [FromQuery] string? search,
        [FromQuery] string? limit,
        [FromQuery] string? offset,
        CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        var parsedLimit = int.TryParse(limit, out var limitValue) ? limitValue : 0;
        var parsedOffset = int.TryParse(offset, out var offsetValue) ? offsetValue : 0;
        return Ok(await declarations.ListAsync(user, status, search, parsedLimit, parsedOffset, cancellationToken));
    }

    [HttpPost]
    public async Task<ActionResult<DeclarationResponse>> Create(
        CreateDeclarationRequest request, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        var created = await declarations.CreateAsync(user, request, cancellationToken);
        return Created($"/api/declarations/{created.Id}", created);
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<JsonObject>> GetDetail(
        string id, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        var detail = await declarations.GetDetailAsync(user, id, cancellationToken);
        if (detail is null)
        {
            throw DomainException.NotFound("declaration_not_found", "Declaration not found");
        }

        // Node returns `{ ...declarationResponse(declaration), workflowSteps }`
        // at the top level (no wrapper); the SPA maps the top-level fields.
        var payload = System.Text.Json.Nodes.JsonNode.Parse(
            System.Text.Json.JsonSerializer.Serialize(detail.Declaration, JsonOptions))!.AsObject();
        payload["workflowSteps"] = System.Text.Json.Nodes.JsonNode.Parse(
            System.Text.Json.JsonSerializer.Serialize(detail.WorkflowSteps, JsonOptions));
        return Ok(payload);
    }

    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions =
        new(System.Text.Json.JsonSerializerDefaults.Web);

    [HttpGet("{id}/audit")]
    public async Task<ActionResult<IReadOnlyList<DeclarationAuditEventDto>>> GetAudit(
        string id, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        return Ok(await declarations.GetAuditAsync(user, id, cancellationToken));
    }

    [HttpPut("{id}")]
    public async Task<ActionResult<DeclarationResponse>> Update(
        string id, UpdateDeclarationRequest request, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        return Ok(await declarations.UpdateAsync(user, id, request, cancellationToken));
    }

    [HttpDelete("{id}")]
    public async Task<ActionResult<MessageResponse>> Delete(
        string id, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        return Ok(await declarations.DeleteAsync(user, id, cancellationToken));
    }

    [HttpPatch("{id}/submit")]
    public async Task<ActionResult<DeclarationResponse>> Submit(
        string id, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        return Ok(await declarations.SubmitAsync(user, id, cancellationToken));
    }

    [HttpPatch("{id}/status")]
    public async Task<ActionResult<DeclarationResponse>> OverrideStatus(
        string id, OverrideStatusRequest request, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        return Ok(await declarations.OverrideStatusAsync(user, id, request.Status, cancellationToken));
    }
}

/// <summary>Port of <c>routes/workflows.ts</c>.</summary>
[ApiController]
[Route("api/workflows")]
public sealed class WorkflowsController(
    WorkflowService workflows,
    ICurrentUserContext currentUser) : ControllerBase
{
    [HttpGet("pending")]
    public async Task<ActionResult<IReadOnlyList<WorkflowQueueItemDto>>> Pending(
        [FromQuery] string? limit, [FromQuery] string? offset, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        var (items, _) = await workflows.FetchActionableQueueAsync(
            user, ParseInt(limit, 100), ParseInt(offset, 0), cancellationToken);
        return Ok(items);
    }

    [HttpGet("queue")]
    public async Task<ActionResult<WorkflowQueueResponse>> Queue(
        [FromQuery] string? limit, [FromQuery] string? offset, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        var (items, total) = await workflows.FetchActionableQueueAsync(
            user, ParseInt(limit, 100), ParseInt(offset, 0), cancellationToken);
        return Ok(new WorkflowQueueResponse(items, total));
    }

    [HttpGet("instances/{declarationId}")]
    public async Task<ActionResult<WorkflowTimelineDto>> Timeline(
        string declarationId, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        return Ok(await workflows.GetTimelineAsync(user, declarationId, cancellationToken));
    }

    [HttpPost("approve")]
    public async Task<ActionResult<ApproveResponse>> Approve(
        WorkflowService.ApproveRequest request, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        return Ok(await workflows.ApproveAsync(user, request, cancellationToken));
    }

    private static int ParseInt(string? value, int fallback) =>
        int.TryParse(value, out var parsed) ? parsed : fallback;
}

public sealed record WorkflowQueueResponse(
    IReadOnlyList<WorkflowQueueItemDto> Items,
    long Total);

/// <summary>Port of <c>routes/admin/workflows.ts</c> (rules CRUD).</summary>
[ApiController]
[Route("api/admin/workflows")]
public sealed class AdminWorkflowsController(
    WorkflowRuleService rules,
    ICurrentUserContext currentUser) : ControllerBase
{
    [HttpGet("rules")]
    public async Task<ActionResult<IReadOnlyList<WorkflowRuleDto>>> List(CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        UserAccessPolicy.RequireAdmin(user);
        return Ok(await rules.ListRulesAsync(cancellationToken));
    }

    [HttpPost("rules")]
    public async Task<ActionResult<WorkflowRuleDto>> Create(
        CreateWorkflowRuleRequest request, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        UserAccessPolicy.RequireAdmin(user);
        var created = await rules.CreateRuleAsync(request, cancellationToken);
        return Created($"/api/admin/workflows/rules/{created.Id}", created);
    }

    [HttpPut("rules/{id:long}")]
    public async Task<ActionResult<WorkflowRuleDto>> Update(
        long id, UpdateWorkflowRuleRequest request, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        UserAccessPolicy.RequireAdmin(user);
        return Ok(await rules.UpdateRuleAsync(id, request, cancellationToken));
    }

    [HttpDelete("rules/{id:long}")]
    public async Task<ActionResult<MessageResponse>> Delete(
        long id, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        UserAccessPolicy.RequireAdmin(user);
        return Ok(await rules.DeleteRuleAsync(id, cancellationToken));
    }
}
