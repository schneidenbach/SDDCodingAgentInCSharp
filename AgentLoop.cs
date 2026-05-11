using Microsoft.Agents.AI;
using OpenAI;
using OpenAI.Responses;
#pragma warning disable OPENAI001

internal sealed record AgentLoopOptions(string ApiKey, string Model);

internal sealed class AgentLoop
{
    private const string Instructions = """
    You are a pragmatic AI coding assistant running inside a C# demo harness.

    For now, you only have the user's prompt and the conversation history. You do not
    have file tools, bash, edit tools, approvals, memory compression, or skills yet.

    Be direct and honest about that limitation. When the user asks for code help,
    reason from the information they provide and ask for missing context instead of
    pretending you inspected files.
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

    private static AIAgent CreateAgent(AgentLoopOptions options)
    {
        return new OpenAIClient(options.ApiKey)
            .GetResponsesClient()
            .AsAIAgent(
                model: options.Model,
                instructions: Instructions,
                name: "SDD Coding Agent");
    }
}
