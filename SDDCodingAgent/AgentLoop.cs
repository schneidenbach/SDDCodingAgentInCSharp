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

    You have file tools: ListFiles, ReadFile, WriteFile, DeleteFile, and EditFile.
    ListFiles and ReadFile can inspect any path the process can access. WriteFile,
    DeleteFile, and EditFile are constrained to the configured root directory.
    For large files, call ReadFile with startLine and lineCount to inspect sections.

    You do not have bash, approvals, memory compression, or skills yet. Be direct
    and honest about those limitations. Prefer reading files before proposing code
    changes when repository context matters.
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
        Console.WriteLine("Type /exit to quit.");

        while (true)
        {
            Console.WriteLine();
            Console.Write("> ");

            var input = Console.ReadLine();
            if (ShouldExit(input))
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(input))
            {
                continue;
            }

            Console.WriteLine();
            Console.Write("assistant: ");

            await foreach (var update in _currentAgent.RunStreamingAsync(input, session))
            {
                Console.Write(update.Text);
            }

            Console.WriteLine();
        }
    }

    private static bool ShouldExit(string? input)
    {
        return input is null ||
            input.Equals("/exit", StringComparison.OrdinalIgnoreCase) ||
            input.Equals("/quit", StringComparison.OrdinalIgnoreCase);
    }

    private static async ValueTask<object?> LogToolInvocationAsync(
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

        return await next(context, cancellationToken);
    }

#pragma warning disable OPENAI001
    private static AIAgent CreateAgent(AgentLoopOptions options)
    {
        var fileTools = new FileTools(options.RootDirectory);
        IList<AITool> tools = fileTools.CreateTools();

        var agent = new OpenAIClient(options.ApiKey)
            .GetResponsesClient()
            .AsAIAgent(
                model: options.Model,
                instructions: Instructions,
                name: "SDD Coding Agent",
                tools: tools);

        return agent
            .AsBuilder()
            .Use(LogToolInvocationAsync)
            .Build();
    }
#pragma warning restore OPENAI001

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
