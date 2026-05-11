using System.ComponentModel;
using Microsoft.Extensions.AI;

internal sealed class AgentModeTools
{
    private readonly Action<string> _enterPlanMode;
    private readonly Action<string> _exitPlanMode;

    public AgentModeTools(Action<string> enterPlanMode, Action<string> exitPlanMode)
    {
        _enterPlanMode = enterPlanMode;
        _exitPlanMode = exitPlanMode;
    }

    public IList<AITool> CreateMainAgentTools()
    {
        return [CreateTool(nameof(EnterPlanMode))];
    }

    public IList<AITool> CreatePlanModeTools()
    {
        return [CreateTool(nameof(ExitPlanMode))];
    }

    [Description("Switches the harness into plan mode for the current user request. Use this when the request should be clarified and planned before code edits.")]
    public string EnterPlanMode(
        [Description("Brief reason plan mode is appropriate for this request.")] string reason = "")
    {
        _enterPlanMode(reason);

        return "Plan mode has been requested. Stop normal implementation; the harness will ask clarifying questions and produce a read-only plan.";
    }

    [Description("Exits plan mode after the user accepts a plan and passes that approved plan back to regular execution.")]
    public string ExitPlanMode(
        [Description("The approved plan to pass to regular execution.")] string plan)
    {
        _exitPlanMode(plan);

        return "Exited plan mode. The approved plan will be executed by the main agent.";
    }

    private AITool CreateTool(string methodName)
    {
        var method = typeof(AgentModeTools).GetMethod(methodName)
            ?? throw new InvalidOperationException($"Could not find mode tool method: {methodName}");

        return AIFunctionFactory.Create(method, this);
    }
}
