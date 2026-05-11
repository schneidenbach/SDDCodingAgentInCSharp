using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;
using System.Text;
using System.Text.Json;

internal sealed record AgentLoopOptions(string ApiKey, string Model, string RootDirectory, string HarnessDirectory);

internal sealed class AgentLoop
{
    private const string UserRole = "user";
    private const string AssistantRole = "assistant";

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
    purpose-built file tool can do the job. The harness stores user and
    assistant messages in local SQLite sessions, but you do not have memory
    compression or skills yet. Be direct and honest about those limitations.
    Prefer reading files before proposing code changes when repository context
    matters.
    """;

    private readonly AgentLoopOptions _options;
    private readonly SessionStore _sessionStore;
    private readonly AIAgent _currentAgent;
    private AgentSession? _currentSession;
    private long? _currentSessionId;
    private bool _currentSessionNeedsHydration;

    public AgentLoop(AgentLoopOptions options)
    {
        _options = options;
        _sessionStore = new SessionStore(options.HarnessDirectory);
        _currentAgent = CreateAgent(options);
    }

    public async Task RunConversationAsync()
    {
        _sessionStore.Initialize();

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

            var sessionId = _currentSessionId ??= _sessionStore.CreateSession(CreateSessionTitle(input));
            IReadOnlyList<StoredMessage> previousMessages = _currentSessionNeedsHydration
                ? _sessionStore.GetMessages(sessionId)
                : [];

            _sessionStore.AddMessage(sessionId, UserRole, input);

            var session = _currentSession ??= await _currentAgent.CreateSessionAsync();

            Console.WriteLine();
            Console.Write("assistant: ");

            var assistantResponse = new StringBuilder();
            var loggedHostedToolUpdates = new HashSet<string>(StringComparer.Ordinal);
            await foreach (var update in RunAgentStreamingAsync(input, session, previousMessages))
            {
                LogHostedToolUpdates(update, loggedHostedToolUpdates);
                Console.Write(update.Text);
                assistantResponse.Append(update.Text);
            }

            Console.WriteLine();

            var assistantText = assistantResponse.ToString();
            if (!string.IsNullOrWhiteSpace(assistantText))
            {
                _sessionStore.AddMessage(sessionId, AssistantRole, assistantText);
            }
        }
    }

    private bool TryHandleSlashCommand(string input)
    {
        if (!input.StartsWith("/", StringComparison.Ordinal))
        {
            return false;
        }

        if (!SlashCommands.TryParse(input, out var command, out var arguments))
        {
            Console.WriteLine($"Unknown slash command: {input.Trim()}");
            return true;
        }

        if (command.Action == SlashCommandAction.ClearContext)
        {
            ClearCurrentContext();
            Console.WriteLine("Context cleared.");
            return true;
        }

        if (command.Action == SlashCommandAction.ResumeSession)
        {
            ResumeSession(arguments);
            return true;
        }

        return true;
    }

    private void ClearCurrentContext()
    {
        _currentSession = null;
        _currentSessionId = null;
        _currentSessionNeedsHydration = false;
    }

    private void ResumeSession(string arguments)
    {
        if (!string.IsNullOrWhiteSpace(arguments))
        {
            if (!long.TryParse(arguments, out var sessionId))
            {
                Console.WriteLine("Usage: /resume [session-id]");
                return;
            }

            ResumeSessionById(sessionId);
            return;
        }

        var sessions = _sessionStore.ListSessions();
        if (sessions.Count == 0)
        {
            Console.WriteLine("No saved sessions.");
            return;
        }

        Console.WriteLine("Recent sessions:");
        foreach (var session in sessions)
        {
            Console.WriteLine(
                $"  {session.Id,4}  {FormatTimestampForDisplay(session.UpdatedAt)}  {session.MessageCount,3} msg  {session.Title}");
        }

        Console.Write("Enter session id to resume, or press Enter to cancel: ");
        var selection = Console.ReadLine();
        if (string.IsNullOrWhiteSpace(selection))
        {
            Console.WriteLine("Resume cancelled.");
            return;
        }

        if (!long.TryParse(selection.Trim(), out var selectedSessionId))
        {
            Console.WriteLine("Invalid session id.");
            return;
        }

        ResumeSessionById(selectedSessionId);
    }

    private void ResumeSessionById(long sessionId)
    {
        var session = _sessionStore.GetSession(sessionId);
        if (session is null)
        {
            Console.WriteLine($"No saved session with id {sessionId}.");
            return;
        }

        _currentSession = null;
        _currentSessionId = session.Id;
        _currentSessionNeedsHydration = true;

        Console.WriteLine($"Resumed session {session.Id}: {session.Title}");
    }

    private async IAsyncEnumerable<AgentResponseUpdate> RunAgentStreamingAsync(
        string input,
        AgentSession session,
        IReadOnlyList<StoredMessage> previousMessages)
    {
        if (_currentSessionNeedsHydration)
        {
            var messages = previousMessages
                .Select(ToChatMessage)
                .Append(new ChatMessage(ChatRole.User, input))
                .ToList();

            await foreach (var update in _currentAgent.RunStreamingAsync(messages, session))
            {
                yield return update;
            }

            _currentSessionNeedsHydration = false;
            yield break;
        }

        await foreach (var update in _currentAgent.RunStreamingAsync(input, session))
        {
            yield return update;
        }
    }

    private static ChatMessage ToChatMessage(StoredMessage message)
    {
        return new ChatMessage(ToChatRole(message.Role), message.Content);
    }

    private static ChatRole ToChatRole(string role)
    {
        if (role.Equals(UserRole, StringComparison.OrdinalIgnoreCase))
        {
            return ChatRole.User;
        }

        if (role.Equals(AssistantRole, StringComparison.OrdinalIgnoreCase))
        {
            return ChatRole.Assistant;
        }

        return new ChatRole(role);
    }

    private static bool ShouldExit(string? input)
    {
        return input is null ||
            input.Equals("/exit", StringComparison.OrdinalIgnoreCase) ||
            input.Equals("/quit", StringComparison.OrdinalIgnoreCase);
    }

    private static string CreateSessionTitle(string input)
    {
        var title = string.Join(' ', input.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        if (string.IsNullOrWhiteSpace(title))
        {
            return "Untitled session";
        }

        const int maxLength = 64;
        return title.Length <= maxLength
            ? title
            : $"{title[..maxLength].TrimEnd()}...";
    }

    private static string FormatTimestampForDisplay(DateTimeOffset value)
    {
        return value.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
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
