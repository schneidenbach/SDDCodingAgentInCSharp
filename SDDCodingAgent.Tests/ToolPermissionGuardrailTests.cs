using Microsoft.Extensions.AI;
using Xunit;

public sealed class ToolPermissionGuardrailTests
{
    [Fact]
    public async Task InvokeAsync_ExecutesToolWhenApproved()
    {
        var guardrail = new ToolPermissionGuardrail(
            [nameof(BashTools.Bash)],
            _ => ToolApprovalResponse.Approved);
        var executed = false;

        var result = await guardrail.InvokeAsync(
            CreateBashContext(),
            (_, _) =>
            {
                executed = true;
                return ValueTask.FromResult<object?>("executed");
            },
            CancellationToken.None);

        Assert.True(executed);
        Assert.Equal("executed", result);
    }

    [Fact]
    public async Task InvokeAsync_DoesNotExecuteToolWhenDenied()
    {
        var guardrail = new ToolPermissionGuardrail(
            [nameof(BashTools.Bash)],
            _ => ToolApprovalResponse.Denied);
        var executed = false;

        var result = await guardrail.InvokeAsync(
            CreateBashContext(),
            (_, _) =>
            {
                executed = true;
                return ValueTask.FromResult<object?>("executed");
            },
            CancellationToken.None);

        Assert.False(executed);
        Assert.Equal("Permission denied by user. The tool was not executed.", result);
    }

    [Fact]
    public async Task InvokeAsync_ReturnsCancellationMessageWhenCancelled()
    {
        var guardrail = new ToolPermissionGuardrail(
            [nameof(BashTools.Bash)],
            _ => ToolApprovalResponse.Cancelled);
        var executed = false;

        var result = await guardrail.InvokeAsync(
            CreateBashContext(),
            (_, _) =>
            {
                executed = true;
                return ValueTask.FromResult<object?>("executed");
            },
            CancellationToken.None);

        Assert.False(executed);
        Assert.Contains("Tool call cancelled by user", Assert.IsType<string>(result));
    }

    [Fact]
    public async Task InvokeAsync_DoesNotPromptOrExecuteWhenJudgeDenies()
    {
        var promptWasCalled = false;
        var executed = false;
        var guardrail = new ToolPermissionGuardrail(
            [nameof(BashTools.Bash)],
            _ =>
            {
                promptWasCalled = true;
                return ToolApprovalResponse.Approved;
            },
            CreateJudges(false, "Too risky."));

        var result = await guardrail.InvokeAsync(
            CreateBashContext(),
            (_, _) =>
            {
                executed = true;
                return ValueTask.FromResult<object?>("executed");
            },
            CancellationToken.None);

        Assert.False(promptWasCalled);
        Assert.False(executed);
        Assert.Equal("Denied by LLM judge: Too risky.", result);
    }

    [Fact]
    public async Task InvokeAsync_PromptsWhenJudgeAllows()
    {
        var promptWasCalled = false;
        var executed = false;
        var guardrail = new ToolPermissionGuardrail(
            [nameof(BashTools.Bash)],
            _ =>
            {
                promptWasCalled = true;
                return ToolApprovalResponse.Approved;
            },
            CreateJudges(true, "Looks safe."));

        var result = await guardrail.InvokeAsync(
            CreateBashContext(),
            (_, _) =>
            {
                executed = true;
                return ValueTask.FromResult<object?>("executed");
            },
            CancellationToken.None);

        Assert.True(promptWasCalled);
        Assert.True(executed);
        Assert.Equal("executed", result);
    }

    private static FunctionInvocationContext CreateBashContext()
    {
        return new FunctionInvocationContext
        {
            Function = (AIFunction)new BashTools(Path.GetTempPath())
                .CreateTools()
                .Single(tool => tool is AIFunction function && function.Name == nameof(BashTools.Bash)),
            Arguments = new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["command"] = "pwd"
            })
        };
    }

    private static Dictionary<string, Func<ToolPermissionRequest, CancellationToken, Task<ToolJudgeDecision>>> CreateJudges(
        bool shouldBeAllowed,
        string reason)
    {
        return new Dictionary<string, Func<ToolPermissionRequest, CancellationToken, Task<ToolJudgeDecision>>>
        {
            [nameof(BashTools.Bash)] = (_, _) => Task.FromResult(new ToolJudgeDecision(shouldBeAllowed, reason))
        };
    }
}
