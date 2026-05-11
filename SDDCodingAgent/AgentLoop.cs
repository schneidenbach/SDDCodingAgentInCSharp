using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;
using System.Text.Json;

internal sealed record AgentLoopOptions(string ApiKey, string Model, string RootDirectory);

internal sealed class AgentLoop
{
    private const string Instructions = """
    You are a pragmatic AI coding assistant running inside a C# demo harness.

    You have file tools: ListFiles, ReadFile, SearchFiles, WriteFile, DeleteFile,
    and EditFile. ListFiles, ReadFile, and SearchFiles can inspect any path the
    process can access. WriteFile, DeleteFile, and EditFile are constrained to the
    configured root directory. You also have Bash for shell commands and hosted
    web search for current information and documentation.
    For large files, call ReadFile with startLine and lineCount to inspect sections.

    Bash commands are first reviewed by an LLM judge, then require host approval
    before they run. For commands expected to keep running, such as dotnet run,
    dev servers, and watchers, call Bash with runInBackground=true, then use
    ReadBashProcess or StopBashProcess. Prefer file tools before Bash when a
    purpose-built file tool can do the job. You do not have memory compression
    or skills yet. Be direct and honest about those limitations. Prefer reading
    files before proposing code changes when repository context matters.
    """;

    private readonly AgentLoopOptions _options;
    private readonly AIAgent _currentAgent;
    private AgentSession? _currentSession;

    public AgentLoop(AgentLoopOptions options)
    {
        _options = options;
        _currentAgent = CreateAgent(options);
    }

    public async Task RunConversationAsync()
    {
        var session = _currentSession ??= await _currentAgent.CreateSessionAsync();

        Console.WriteLine($"SDD Coding Agent ({_options.Model})");
        Console.WriteLine("Type / for commands. Type /exit to quit.");

        while (true)
        {
            Console.WriteLine();

            var input = ConsoleInput.ReadLineWithSlashCommands(SlashCommands.All);
            if (ShouldExit(input))
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(input))
            {
                continue;
            }

            if (TryHandleSlashCommand(input))
            {
                continue;
            }

            session = _currentSession ??= await _currentAgent.CreateSessionAsync();

            Console.WriteLine();
            Console.Write("assistant: ");

            var loggedHostedToolUpdates = new HashSet<string>(StringComparer.Ordinal);
            await foreach (var update in _currentAgent.RunStreamingAsync(input, session))
            {
                LogHostedToolUpdates(update, loggedHostedToolUpdates);
                Console.Write(update.Text);
            }

            Console.WriteLine();
        }
    }

    private bool TryHandleSlashCommand(string input)
    {
        if (!input.StartsWith("/", StringComparison.Ordinal))
        {
            return false;
        }

        if (!SlashCommands.TryGet(input, out var command))
        {
            Console.WriteLine($"Unknown slash command: {input.Trim()}");
            return true;
        }

        if (command.Action == SlashCommandAction.ClearContext)
        {
            _currentSession = null;
            Console.WriteLine("Context cleared.");
            return true;
        }

        return true;
    }

    private static bool ShouldExit(string? input)
    {
        return input is null ||
            input.Equals("/exit", StringComparison.OrdinalIgnoreCase) ||
            input.Equals("/quit", StringComparison.OrdinalIgnoreCase);
    }

    private static async ValueTask<object?> LogAndGuardToolInvocationAsync(
        ToolPermissionGuardrail permissionGuardrail,
        AIAgent agent,
        FunctionInvocationContext context,
        Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>> next,
        CancellationToken cancellationToken)
    {
        Console.WriteLine();
        Console.WriteLine($"[tool] {context.Function.Name}");

        foreach (var argument in context.Arguments)
        {
            Console.WriteLine($"       {argument.Key}: {FormatArgument(argument.Value)}");
        }

        return await permissionGuardrail.InvokeAsync(context, next, cancellationToken);
    }

    private static void LogHostedToolUpdates(AgentResponseUpdate update, ISet<string> loggedUpdates)
    {
        foreach (var content in update.Contents)
        {
            if (content is WebSearchToolCallContent webSearchCall)
            {
                var queries = webSearchCall.Queries is null
                    ? string.Empty
                    : string.Join(", ", webSearchCall.Queries);
                var key = $"web_search:{webSearchCall.CallId}:{queries}";

                if (loggedUpdates.Add(key))
                {
                    Console.WriteLine();
                    Console.WriteLine("[tool] HostedWebSearch");
                    Console.WriteLine($"       queries: {FormatArgument(string.IsNullOrWhiteSpace(queries) ? "(not available)" : queries)}");
                }
            }
        }
    }

#pragma warning disable OPENAI001
    private static AIAgent CreateAgent(AgentLoopOptions options)
    {
        var fileTools = new FileTools(options.RootDirectory);
        var bashTools = new BashTools(options.RootDirectory);
        var bashJudge = new BashCommandJudge(options.ApiKey, options.Model, options.RootDirectory);
        var permissionGuardrail = new ToolPermissionGuardrail(
            [nameof(BashTools.Bash), nameof(FileTools.DeleteFile)],
            PromptForToolApproval,
            new Dictionary<string, Func<ToolPermissionRequest, CancellationToken, Task<ToolJudgeDecision>>>
            {
                [nameof(BashTools.Bash)] = bashJudge.JudgeAsync
            });

        IList<AITool> tools = fileTools.CreateTools();
        foreach (var tool in bashTools.CreateTools())
        {
            tools.Add(tool);
        }

        tools.Add(new HostedWebSearchTool());

        var agent = new OpenAIClient(options.ApiKey)
            .GetResponsesClient()
            .AsAIAgent(
                model: options.Model,
                instructions: Instructions,
                name: "SDD Coding Agent",
                tools: tools);

        return agent
            .AsBuilder()
            .Use((agent, context, next, cancellationToken) =>
                LogAndGuardToolInvocationAsync(permissionGuardrail, agent, context, next, cancellationToken))
            .Build();
    }
#pragma warning restore OPENAI001

    private static ToolApprovalResponse PromptForToolApproval(ToolPermissionRequest request)
    {
        Console.WriteLine("[permission] approval required");
        Console.WriteLine($"             tool: {request.ToolName}");
        Console.Write("Approve tool call? [y]es / [n]o / [Esc] cancel ");

        if (Console.IsInputRedirected)
        {
            return ParseApprovalResponse(Console.ReadLine());
        }

        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key is ConsoleKey.Y)
            {
                Console.WriteLine("yes");
                return ToolApprovalResponse.Approved;
            }

            if (key.Key is ConsoleKey.N or ConsoleKey.Enter)
            {
                Console.WriteLine("no");
                return ToolApprovalResponse.Denied;
            }

            if (key.Key is ConsoleKey.Escape)
            {
                Console.WriteLine("cancel");
                return ToolApprovalResponse.Cancelled;
            }
        }
    }

    private static ToolApprovalResponse ParseApprovalResponse(string? response)
    {
        response = response?.Trim();
        if (response is not null &&
            (response.Equals("y", StringComparison.OrdinalIgnoreCase) ||
                response.Equals("yes", StringComparison.OrdinalIgnoreCase)))
        {
            return ToolApprovalResponse.Approved;
        }

        if (response is not null && response.Equals("cancel", StringComparison.OrdinalIgnoreCase))
        {
            return ToolApprovalResponse.Cancelled;
        }

        return ToolApprovalResponse.Denied;
    }

    private static string FormatArgument(object? value)
    {
        var text = value switch
        {
            null => "null",
            string stringValue => stringValue,
            JsonElement json => json.ToString(),
            _ => value.ToString() ?? string.Empty
        };

        text = text
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);

        const int maxLength = 500;
        return text.Length <= maxLength
            ? $"\"{text}\""
            : $"\"{text[..maxLength]}...\" ({text.Length} chars)";
    }
}
