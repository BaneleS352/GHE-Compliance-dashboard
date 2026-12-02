using Backend.Contracts;

namespace Backend.Contracts;

public sealed record WorkflowQueueItemDto(DeclarationResponse Declaration, WorkflowStepDto Step);

public sealed record WorkflowTimelineDto(string DeclarationId, IReadOnlyList<WorkflowStepDto> Steps);

public sealed record ApproveResponse(
    string DeclarationId,
    string NewStatus,
    WorkflowStepDto CurrentStep,
    IReadOnlyList<WorkflowStepDto> WorkflowSteps);

// ---------- Admin workflow rules ----------

public sealed record WorkflowRuleStepDto(int Order, string Role, string Label);

public sealed record WorkflowRuleDto(
    long Id,
    string Name,
    string Condition,
    int Priority,
    IReadOnlyList<WorkflowRuleStepDto> Steps);

public sealed record CreateWorkflowRuleRequest(
    string Name,
    string Condition,
    int Priority,
    IReadOnlyList<WorkflowRuleStepDto> Steps);

public sealed record UpdateWorkflowRuleRequest(
    string? Name,
    string? Condition,
    int? Priority,
    IReadOnlyList<WorkflowRuleStepDto>? Steps);
