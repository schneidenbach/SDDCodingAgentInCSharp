using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;
using System.Text;
using System.Text.Json;

internal sealed record AgentLoopOptions(
    string ApiKey,
    string Model,
    string RootDirectory,
    string HarnessDirectory,
    string? SkillsDirectory);

internal sealed class AgentLoop
{
    private const string UserRole = "user";
    private const string AssistantRole = "assistant";
    private const string CompactedSummaryPrefix = "Compacted prior conversation context:";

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
    assistant messages in local SQLite sessions and can compact older chat
    history into a summary. Prefer reading files before proposing code changes
    when repository context matters.
    """;

    private readonly AgentLoopOptions _options;
    private readonly SessionStore _sessionStore;
    private readonly ChatCompactor _chatCompactor;
    private readonly DebugLogger _debugLogger;
    private readonly AIAgent _currentAgent;
    private AgentSession? _currentSession;
    private long? _currentSessionId;
    private bool _currentSessionNeedsHydration;

    public AgentLoop(AgentLoopOptions options)
    {
        _options = options;
        _sessionStore = new SessionStore(options.HarnessDirectory);
        _debugLogger = new DebugLogger();
        _chatCompactor = new ChatCompactor(options.ApiKey, options.Model, _debugLogger);
        _currentAgent = CreateAgent(options, _debugLogger);
    }

    public async Task RunConversationAsync()
    {
        _sessionStore.Initialize();

        Console.WriteLine($"SDD Coding Agent ({_options.Model})");
        Console.WriteLine("Type / for commands. Type /exit to quit.");
        Console.WriteLine(_options.SkillsDirectory is null
            ? "Skills: none"
            : $"Skills: {_options.SkillsDirectory}");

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

            if (await TryHandleSlashCommandAsync(input))
            {
                continue;
            }

            var sessionId = _currentSessionId ??= _sessionStore.CreateSession(CreateSessionTitle(input));
            var useExplicitContext = _currentSessionNeedsHydration || _debugLogger.IsEnabled;
            var previousContext = useExplicitContext
                ? _sessionStore.GetContextSinceLatestSummary(sessionId)
                : new StoredConversationContext(null, []);

            _sessionStore.AddMessage(sessionId, UserRole, input);

            var session = useExplicitContext
                ? await _currentAgent.CreateSessionAsync()
                : _currentSession ??= await _currentAgent.CreateSessionAsync();
            if (useExplicitContext && !_debugLogger.IsEnabled)
            {
                _currentSession = session;
            }

            Console.WriteLine();
            LogMainAgentRequest(input, previousContext, useExplicitContext);
            Console.Write("assistant: ");

            var assistantResponse = new StringBuilder();
            var loggedHostedToolUpdates = new HashSet<string>(StringComparer.Ordinal);
            await foreach (var update in RunAgentStreamingAsync(input, session, previousContext, useExplicitContext))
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

    private async Task<bool> TryHandleSlashCommandAsync(string input)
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

        if (command.Action == SlashCommandAction.CompactSession)
        {
            await CompactCurrentSessionAsync();
            return true;
        }

        if (command.Action == SlashCommandAction.ToggleDebug)
        {
            ToggleDebug(arguments);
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

    private void ToggleDebug(string arguments)
    {
        var enabled = arguments.Trim() switch
        {
            "" => !_debugLogger.IsEnabled,
            var value when value.Equals("on", StringComparison.OrdinalIgnoreCase) => true,
            var value when value.Equals("off", StringComparison.OrdinalIgnoreCase) => false,
            _ => (bool?)null
        };

        if (enabled is null)
        {
            Console.WriteLine("Usage: /debug [on|off]");
            return;
        }

        _debugLogger.SetEnabled(enabled.Value);
        _currentSession = null;
        _currentSessionNeedsHydration = _currentSessionId is not null;

        Console.WriteLine(_debugLogger.IsEnabled
            ? "Debug logging enabled."
            : "Debug logging disabled.");
    }

    private async Task CompactCurrentSessionAsync()
    {
        if (_currentSessionId is not { } sessionId)
        {
            Console.WriteLine("Nothing to compact yet.");
            return;
        }

        var context = _sessionStore.GetContextSinceLatestSummary(sessionId);
        if (context.Messages.Count == 0)
        {
            Console.WriteLine("Nothing new to compact.");
            return;
        }

        Console.WriteLine("Compacting current session...");

        var summary = await _chatCompactor.CompactAsync(context);
        var throughMessageId = context.Messages[^1].Id;
        var summaryId = _sessionStore.AddSummary(sessionId, throughMessageId, summary);

        _currentSession = null;
        _currentSessionNeedsHydration = true;

        Console.WriteLine($"Compacted session {sessionId} through message {throughMessageId} into summary {summaryId}.");
    }

    private async IAsyncEnumerable<AgentResponseUpdate> RunAgentStreamingAsync(
        string input,
        AgentSession session,
        StoredConversationContext previousContext,
        bool useExplicitContext)
    {
        if (useExplicitContext)
        {
            var messages = ToChatMessages(previousContext, input);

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

    private void LogMainAgentRequest(
        string input,
        StoredConversationContext previousContext,
        bool useExplicitContext)
    {
        if (!_debugLogger.IsEnabled)
        {
            return;
        }

        var messages = new List<DebugMessage>
        {
            new("system", Instructions)
        };

        if (useExplicitContext)
        {
            messages.AddRange(ToChatMessages(previousContext, input).Select(ToDebugMessage));
        }
        else
        {
            messages.Add(new DebugMessage(UserRole, input));
        }

        _debugLogger.LogLlmRequest("main agent", _options.Model, messages);
    }

    private static List<ChatMessage> ToChatMessages(StoredConversationContext context, string input)
    {
        var messages = new List<ChatMessage>();
        if (context.Summary is not null)
        {
            messages.Add(new ChatMessage(
                ChatRole.User,
                $"{CompactedSummaryPrefix}\n{context.Summary.Content}"));
        }

        messages.AddRange(context.Messages.Select(ToChatMessage));
        messages.Add(new ChatMessage(ChatRole.User, input));

        return messages;
    }

    private static DebugMessage ToDebugMessage(ChatMessage message)
    {
        return new DebugMessage(message.Role.Value, message.Text);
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
        Console.WriteLine(IsSkillFunction(context.Function.Name)
            ? $"[skill] {context.Function.Name}"
            : $"[tool] {context.Function.Name}");

        foreach (var argument in context.Arguments)
        {
            Console.WriteLine($"       {argument.Key}: {FormatArgument(argument.Value)}");
        }

        return await permissionGuardrail.InvokeAsync(context, next, cancellationToken);
    }

    private static bool IsSkillFunction(string functionName)
    {
        return functionName is "load_skill" or "read_skill_resource" or "run_skill_script";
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

#pragma warning disable OPENAI001, MAAI001
    private static AIAgent CreateAgent(AgentLoopOptions options, DebugLogger debugLogger)
    {
        var fileTools = new FileTools(options.RootDirectory);
        var bashTools = new BashTools(options.RootDirectory);
        var bashJudge = new BashCommandJudge(options.ApiKey, options.Model, options.RootDirectory, debugLogger);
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
        var contextProviders = new List<AIContextProvider>();
        if (options.SkillsDirectory is not null)
        {
            contextProviders.Add(new AgentSkillsProvider(
                options.SkillsDirectory,
                fileOptions: new AgentFileSkillsSourceOptions
                {
                    ScriptDirectories = []
                },
                options: new AgentSkillsProviderOptions
                {
                    DisableCaching = true
                }));
        }

        var agent = new OpenAIClient(options.ApiKey)
            .GetResponsesClient()
            .AsAIAgent(new ChatClientAgentOptions
            {
                Name = "SDD Coding Agent",
                ChatOptions = new ChatOptions
                {
                    Instructions = Instructions,
                    Tools = tools
                },
                AIContextProviders = contextProviders
            }, model: options.Model);

        return agent
            .AsBuilder()
            .Use((agent, context, next, cancellationToken) =>
                LogAndGuardToolInvocationAsync(permissionGuardrail, agent, context, next, cancellationToken))
            .Build();
    }
#pragma warning restore OPENAI001, MAAI001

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
