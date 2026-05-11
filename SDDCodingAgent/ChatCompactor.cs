using OpenAI;
using OpenAI.Chat;
using System.Text;

internal sealed class ChatCompactor
{
    private const string Instructions = """
    You compact coding-agent chat history for a local demo harness.

    Create a concise but useful summary that can replace all prior chat context.
    Preserve:
    - the user's goals, preferences, and guardrails
    - important implementation decisions and constraints
    - files, classes, methods, commands, test results, and errors that matter
    - current state, unresolved work, and next steps

    Omit pleasantries, repeated confirmations, and low-value transcript detail.
    If an existing compacted summary is provided, fold it into the new summary.
    Return only the compacted summary.
    """;

    private readonly ChatClient _chatClient;
    private readonly DebugLogger _debugLogger;
    private readonly string _model;

    public ChatCompactor(string apiKey, string model, DebugLogger debugLogger)
    {
        _chatClient = new OpenAIClient(apiKey).GetChatClient(model);
        _debugLogger = debugLogger;
        _model = model;
    }

    public async Task<string> CompactAsync(
        StoredConversationContext context,
        CancellationToken cancellationToken = default)
    {
        var userPrompt = CreateUserPrompt(context);
        _debugLogger.LogLlmRequest(
            "compact",
            _model,
            [
                new DebugMessage("system", Instructions),
                new DebugMessage("user", userPrompt)
            ]);

        var completion = await _chatClient.CompleteChatAsync(
            [
                new SystemChatMessage(Instructions),
                new UserChatMessage(userPrompt)
            ],
            new ChatCompletionOptions
            {
                MaxOutputTokenCount = 2000
            },
            cancellationToken);

        var summary = string.Concat(completion.Value.Content.Select(part => part.Text)).Trim();
        if (string.IsNullOrWhiteSpace(summary))
        {
            throw new InvalidOperationException("Compaction returned an empty summary.");
        }

        return summary;
    }

    private static string CreateUserPrompt(StoredConversationContext context)
    {
        var builder = new StringBuilder();
        builder.AppendLine("Compact this coding-agent session.");
        builder.AppendLine();

        if (context.Summary is not null)
        {
            builder.AppendLine("Existing compacted summary:");
            builder.AppendLine(context.Summary.Content);
            builder.AppendLine();
        }

        builder.AppendLine("Messages since the last compacted summary:");
        foreach (var message in context.Messages)
        {
            builder.Append('[');
            builder.Append(message.Id);
            builder.Append("] ");
            builder.Append(message.Role);
            builder.Append(" at ");
            builder.AppendLine(message.CreatedAt.ToString("O"));
            builder.AppendLine(message.Content);
            builder.AppendLine();
        }

        return builder.ToString();
    }
}
