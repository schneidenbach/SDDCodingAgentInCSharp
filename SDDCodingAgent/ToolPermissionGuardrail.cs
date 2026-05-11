using Microsoft.Extensions.AI;

internal enum ToolApprovalResponse
{
    Approved,
    Denied,
    Cancelled
}

internal sealed record ToolPermissionRequest(string ToolName, IReadOnlyDictionary<string, object?> Arguments);

internal sealed class ToolPermissionGuardrail
{
    private readonly ISet<string> _toolsRequiringApproval;
    private readonly Func<ToolPermissionRequest, ToolApprovalResponse> _approvalPrompt;

    public ToolPermissionGuardrail(
        IEnumerable<string> toolsRequiringApproval,
        Func<ToolPermissionRequest, ToolApprovalResponse> approvalPrompt)
    {
        _toolsRequiringApproval = toolsRequiringApproval.ToHashSet(StringComparer.Ordinal);
        _approvalPrompt = approvalPrompt;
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
}
