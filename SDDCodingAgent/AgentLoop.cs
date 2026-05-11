using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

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
    private static readonly JsonSerializerOptions PlanJsonSerializerOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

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

    You also have EnterPlanMode. Use it when the user explicitly asks to plan
    before implementation, or when a request needs clarification and a reviewed
    plan before code edits.
    """;

    private const string PlanQuestionInstructions = """
    You generate clarifying questions for plan mode in a coding-agent harness.

    Return structured output only. Ask concise questions that materially affect
    the implementation plan. Do not ask for facts the planning agent can inspect
    from the repository with read-only tools. Prefer 2-5 questions when there
    are meaningful unknowns; return an empty list when the request is already
    sufficiently specified.
    """;

    private const string PlanInstructions = """
    You are the read-only planning agent for a C# demo coding harness.

    You may inspect the repository with ListFiles, ReadFile, and SearchFiles.
    You cannot edit, write, delete, run shell commands, or otherwise mutate the
    workspace. Use the user's request, the user's plan-mode answers, and any
    repository context you need to create a practical implementation plan.

    Return a concise plan that the regular coding agent can execute. Include
    the intended files or areas to change, the implementation steps, and the
    verification to run. Do not include filler.
    """;

    private readonly AgentLoopOptions _options;
    private readonly SessionStore _sessionStore;
    private readonly ChatCompactor _chatCompactor;
    private readonly DebugLogger _debugLogger;
    private readonly AgentModeTools _modeTools;
    private readonly AIAgent _currentAgent;
    private readonly AIAgent _planningAgent;
    private readonly IChatClient _planningChatClient;
    private AgentSession? _currentSession;
    private long? _currentSessionId;
    private bool _currentSessionNeedsHydration;
    private bool _isPlanMode;
    private bool _enterPlanModeRequested;
    private string? _enterPlanModeReason;

    public AgentLoop(AgentLoopOptions options)
    {
        _options = options;
        _sessionStore = new SessionStore(options.HarnessDirectory);
        _debugLogger = new DebugLogger();
        _chatCompactor = new ChatCompactor(options.ApiKey, options.Model, _debugLogger);
        _modeTools = new AgentModeTools(RequestEnterPlanMode, ExitPlanMode);
        _currentAgent = CreateAgent(options, _debugLogger, _modeTools);
        _planningAgent = CreatePlanningAgent(options);
        _planningChatClient = CreatePlanningChatClient(options);
    }

    public async Task RunConversationAsync()
    {
        _sessionStore.Initialize();

        Console.WriteLine($"SDD Coding Agent ({_options.Model})");
        Console.WriteLine("Type / for commands. Type /exit to quit.");
        Console.WriteLine("Press Tab at the prompt to toggle plan mode.");
        Console.WriteLine(_options.SkillsDirectory is null
            ? "Skills: none"
            : $"Skills: {_options.SkillsDirectory}");

        while (true)
        {
            Console.WriteLine();

            var inputResult = ConsoleInput.ReadLineWithSlashCommands(SlashCommands.All, _isPlanMode);
            _isPlanMode = inputResult.IsPlanMode;

            var input = inputResult.Text;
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

            if (_isPlanMode)
            {
                await RunPlanModeAsync(input, sessionId, session, previousContext, useExplicitContext);
                continue;
            }

            _enterPlanModeRequested = false;
            _enterPlanModeReason = null;

            var assistantText = await RunMainAgentTurnAsync(input, session, previousContext, useExplicitContext);
            if (!string.IsNullOrWhiteSpace(assistantText))
            {
                _sessionStore.AddMessage(sessionId, AssistantRole, assistantText);
            }

            if (_enterPlanModeRequested)
            {
                await RunPlanModeAsync(input, sessionId, session, previousContext, useExplicitContext);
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

    private async Task<string> RunMainAgentTurnAsync(
        string input,
        AgentSession session,
        StoredConversationContext previousContext,
        bool useExplicitContext)
    {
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

        return assistantResponse.ToString();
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

    private async Task RunPlanModeAsync(
        string originalRequest,
        long sessionId,
        AgentSession mainAgentSession,
        StoredConversationContext previousContext,
        bool useExplicitContext)
    {
        _isPlanMode = true;

        var enterPlanModeReason = _enterPlanModeReason;
        _enterPlanModeRequested = false;
        _enterPlanModeReason = null;

        if (!string.IsNullOrWhiteSpace(enterPlanModeReason))
        {
            Console.WriteLine();
            Console.WriteLine($"[plan mode] {enterPlanModeReason}");
        }

        var questions = await GeneratePlanQuestionsAsync(originalRequest, previousContext);
        var answers = AskPlanQuestions(questions);
        if (answers.Count > 0)
        {
            _sessionStore.AddMessage(sessionId, UserRole, FormatPlanAnswers(answers));
        }

        var plan = await GeneratePlanAsync(originalRequest, previousContext, answers);
        if (string.IsNullOrWhiteSpace(plan))
        {
            Console.WriteLine("Plan mode did not produce a plan.");
            return;
        }

        Console.WriteLine();
        Console.WriteLine("plan:");
        Console.WriteLine(plan);
        _sessionStore.AddMessage(sessionId, AssistantRole, plan);

        if (!PromptForPlanApproval())
        {
            Console.WriteLine("Plan not accepted. Staying in plan mode.");
            return;
        }

        _modeTools.ExitPlanMode(plan);

        var executionInput = CreatePlanExecutionPrompt(originalRequest, plan, answers);
        _sessionStore.AddMessage(sessionId, UserRole, executionInput);

        var assistantText = await RunMainAgentTurnAsync(
            executionInput,
            mainAgentSession,
            previousContext,
            useExplicitContext);
        if (!string.IsNullOrWhiteSpace(assistantText))
        {
            _sessionStore.AddMessage(sessionId, AssistantRole, assistantText);
        }
    }

    private async Task<IReadOnlyList<PlanQuestion>> GeneratePlanQuestionsAsync(
        string originalRequest,
        StoredConversationContext previousContext)
    {
        var prompt = $"""
        The user has entered plan mode for this request:

        {originalRequest}

        Generate the clarifying questions to ask before creating the plan.
        """;

        var messages = ToChatMessages(previousContext, prompt);
        LogStructuredRequest("plan questions", PlanQuestionInstructions, messages);

        var response = await _planningChatClient.GetResponseAsync<PlanQuestionSet>(
            messages,
            PlanJsonSerializerOptions,
            new ChatOptions
            {
                Instructions = PlanQuestionInstructions,
                MaxOutputTokens = 1000,
                Reasoning = new ReasoningOptions
                {
                    Effort = ReasoningEffort.ExtraHigh
                }
            },
            useJsonSchemaResponseFormat: true);

        if (!response.TryGetResult(out var questionSet) || questionSet is null)
        {
            return [];
        }

        return questionSet.Questions
            .Where(question => !string.IsNullOrWhiteSpace(question.Question))
            .Take(6)
            .ToList();
    }

    private IReadOnlyList<PlanAnswer> AskPlanQuestions(IReadOnlyList<PlanQuestion> questions)
    {
        if (questions.Count == 0)
        {
            return [];
        }

        Console.WriteLine();
        Console.WriteLine("plan mode: answer these before I draft the plan.");

        var answers = new List<PlanAnswer>();
        for (var index = 0; index < questions.Count; index++)
        {
            var question = questions[index].Question.Trim();
            Console.Write($"  {index + 1}. {question} ");
            var answer = Console.ReadLine()?.Trim();
            answers.Add(new PlanAnswer(question, string.IsNullOrWhiteSpace(answer) ? "(no answer)" : answer));
        }

        return answers;
    }

    private async Task<string> GeneratePlanAsync(
        string originalRequest,
        StoredConversationContext previousContext,
        IReadOnlyList<PlanAnswer> answers)
    {
        var prompt = CreatePlanPrompt(originalRequest, answers);
        var messages = ToChatMessages(previousContext, prompt);
        LogStructuredRequest("plan agent", PlanInstructions, messages);

        var session = await _planningAgent.CreateSessionAsync();
        var plan = new StringBuilder();
        await foreach (var update in _planningAgent.RunStreamingAsync(messages, session))
        {
            plan.Append(update.Text);
        }

        return plan.ToString().Trim();
    }

    private void RequestEnterPlanMode(string reason)
    {
        _enterPlanModeRequested = true;
        _enterPlanModeReason = string.IsNullOrWhiteSpace(reason)
            ? null
            : reason.Trim();
    }

    private void ExitPlanMode(string plan)
    {
        _isPlanMode = false;
        _enterPlanModeRequested = false;
        _enterPlanModeReason = null;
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

    private void LogStructuredRequest(
        string name,
        string instructions,
        IEnumerable<ChatMessage> messages)
    {
        if (!_debugLogger.IsEnabled)
        {
            return;
        }

        _debugLogger.LogLlmRequest(
            name,
            _options.Model,
            [new DebugMessage("system", instructions), .. messages.Select(ToDebugMessage)]);
    }

    private static string CreatePlanPrompt(string originalRequest, IReadOnlyList<PlanAnswer> answers)
    {
        var builder = new StringBuilder();
        builder.AppendLine("Create an implementation plan for this request.");
        builder.AppendLine();
        builder.AppendLine("Original request:");
        builder.AppendLine(originalRequest);
        builder.AppendLine();

        if (answers.Count > 0)
        {
            builder.AppendLine("Plan-mode answers:");
            foreach (var answer in answers)
            {
                builder.AppendLine($"- Q: {answer.Question}");
                builder.AppendLine($"  A: {answer.Answer}");
            }

            builder.AppendLine();
        }

        builder.AppendLine("Inspect repository files if needed, then return the plan.");
        return builder.ToString();
    }

    private static string CreatePlanExecutionPrompt(
        string originalRequest,
        string approvedPlan,
        IReadOnlyList<PlanAnswer> answers)
    {
        var builder = new StringBuilder();
        builder.AppendLine("The user approved this plan. Execute it now in regular mode.");
        builder.AppendLine();
        builder.AppendLine("Original request:");
        builder.AppendLine(originalRequest);
        builder.AppendLine();

        if (answers.Count > 0)
        {
            builder.AppendLine("Plan-mode answers:");
            foreach (var answer in answers)
            {
                builder.AppendLine($"- Q: {answer.Question}");
                builder.AppendLine($"  A: {answer.Answer}");
            }

            builder.AppendLine();
        }

        builder.AppendLine("Approved plan:");
        builder.AppendLine(approvedPlan);
        return builder.ToString();
    }

    private static string FormatPlanAnswers(IReadOnlyList<PlanAnswer> answers)
    {
        var builder = new StringBuilder();
        builder.AppendLine("Plan-mode answers:");
        foreach (var answer in answers)
        {
            builder.AppendLine($"- Q: {answer.Question}");
            builder.AppendLine($"  A: {answer.Answer}");
        }

        return builder.ToString().TrimEnd();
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
    private static AIAgent CreateAgent(
        AgentLoopOptions options,
        DebugLogger debugLogger,
        AgentModeTools modeTools)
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

        foreach (var tool in modeTools.CreateMainAgentTools())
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

    private static AIAgent CreatePlanningAgent(AgentLoopOptions options)
    {
        var fileTools = new FileTools(options.RootDirectory);
        var permissionGuardrail = new ToolPermissionGuardrail([], PromptForToolApproval);

        var agent = new OpenAIClient(options.ApiKey)
            .GetResponsesClient()
            .AsAIAgent(new ChatClientAgentOptions
            {
                Name = "SDD Coding Agent Plan Mode",
                ChatOptions = new ChatOptions
                {
                    Instructions = PlanInstructions,
                    Tools = fileTools.CreateReadOnlyTools()
                }
            }, model: options.Model);

        return agent
            .AsBuilder()
            .Use((agent, context, next, cancellationToken) =>
                LogAndGuardToolInvocationAsync(permissionGuardrail, agent, context, next, cancellationToken))
            .Build();
    }

    private static IChatClient CreatePlanningChatClient(AgentLoopOptions options)
    {
        return new OpenAIClient(options.ApiKey)
            .GetResponsesClient()
            .AsIChatClient(options.Model);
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

    private static bool PromptForPlanApproval()
    {
        Console.WriteLine();
        Console.Write("Accept plan and execute? [y]es / [n]o ");

        if (Console.IsInputRedirected)
        {
            return IsYes(Console.ReadLine());
        }

        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key is ConsoleKey.Y)
            {
                Console.WriteLine("yes");
                return true;
            }

            if (key.Key is ConsoleKey.N or ConsoleKey.Enter or ConsoleKey.Escape)
            {
                Console.WriteLine("no");
                return false;
            }
        }
    }

    private static ToolApprovalResponse ParseApprovalResponse(string? response)
    {
        response = response?.Trim();
        if (IsYes(response))
        {
            return ToolApprovalResponse.Approved;
        }

        if (response is not null && response.Equals("cancel", StringComparison.OrdinalIgnoreCase))
        {
            return ToolApprovalResponse.Cancelled;
        }

        return ToolApprovalResponse.Denied;
    }

    private static bool IsYes(string? response)
    {
        response = response?.Trim();

        return response is not null &&
            (response.Equals("y", StringComparison.OrdinalIgnoreCase) ||
                response.Equals("yes", StringComparison.OrdinalIgnoreCase));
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
