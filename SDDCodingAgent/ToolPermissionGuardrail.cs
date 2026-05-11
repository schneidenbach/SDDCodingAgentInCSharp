using Microsoft.Extensions.AI;

internal enum ToolApprovalResponse
{
    Approved,
    Denied,
    Cancelled
}

internal sealed record ToolPermissionRequest(string ToolName, IReadOnlyDictionary<string, object?> Arguments);

internal sealed record ToolJudgeDecision(bool ShouldBeAllowed, string Reason);

internal sealed class ToolPermissionGuardrail
{
    private readonly IReadOnlyDictionary<string, Func<ToolPermissionRequest, CancellationToken, Task<ToolJudgeDecision>>> _judges;
    private readonly ISet<string> _toolsRequiringApproval;
    private readonly Func<ToolPermissionRequest, ToolApprovalResponse> _approvalPrompt;

    public ToolPermissionGuardrail(
        IEnumerable<string> toolsRequiringApproval,
        Func<ToolPermissionRequest, ToolApprovalResponse> approvalPrompt,
        IReadOnlyDictionary<string, Func<ToolPermissionRequest, CancellationToken, Task<ToolJudgeDecision>>>? judges = null)
    {
        _toolsRequiringApproval = toolsRequiringApproval.ToHashSet(StringComparer.Ordinal);
        _approvalPrompt = approvalPrompt;
        _judges = judges is null
            ? new Dictionary<string, Func<ToolPermissionRequest, CancellationToken, Task<ToolJudgeDecision>>>(StringComparer.Ordinal)
            : new Dictionary<string, Func<ToolPermissionRequest, CancellationToken, Task<ToolJudgeDecision>>>(judges, StringComparer.Ordinal);
    }

    public async ValueTask<object?> InvokeAsync(
        FunctionInvocationContext context,
        Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>> next,
        CancellationToken cancellationToken)
    {
        if (!_toolsRequiringApproval.Contains(context.Function.Name))
        {
            return await next(context, cancellationToken);
        }

        var request = new ToolPermissionRequest(context.Function.Name, context.Arguments);
        if (_judges.TryGetValue(context.Function.Name, out var judgeAsync))
        {
            var judgeDecision = await JudgeToolCallAsync(judgeAsync, request, cancellationToken);
            Console.WriteLine($"[llm-judge] {(judgeDecision.ShouldBeAllowed ? "allowed" : "denied")}: {judgeDecision.Reason}");

            if (!judgeDecision.ShouldBeAllowed)
            {
                return $"Denied by LLM judge: {judgeDecision.Reason}";
            }
        }

        var response = _approvalPrompt(request);

        if (response == ToolApprovalResponse.Approved)
        {
            Console.WriteLine("[permission] approved by user");
            return await next(context, cancellationToken);
        }

        if (response == ToolApprovalResponse.Cancelled)
        {
            Console.WriteLine("[permission] cancelled by user");
            return "Tool call cancelled by user. The tool was not executed. Choose a different approach or ask the user what to do next.";
        }

        Console.WriteLine("[permission] denied by user");
        return "Permission denied by user. The tool was not executed.";
    }

    private static async Task<ToolJudgeDecision> JudgeToolCallAsync(
        Func<ToolPermissionRequest, CancellationToken, Task<ToolJudgeDecision>> judgeAsync,
        ToolPermissionRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await judgeAsync(request, cancellationToken);
        }
        catch (Exception exception)
        {
            return new ToolJudgeDecision(
                false,
                $"Judge failed before tool execution: {exception.GetType().Name}: {exception.Message}");
        }
    }
}
