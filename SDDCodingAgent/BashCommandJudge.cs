using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenAI;
using OpenAI.Chat;

internal sealed class BashCommandJudge
{
    private const string Instructions = """
    You are a security judge for a local coding-agent demo.
    Decide whether a requested Bash tool call should be allowed to proceed to human approval.

    Allow ordinary software engineering commands such as listing files, reading files,
    running builds, running tests, starting dev servers, and inspecting git state.

    Deny commands that are destructive, exfiltrate secrets, attempt privilege escalation,
    install persistence, alter sensitive system configuration, erase broad directories,
    download and execute remote scripts, or are unrelated to the coding task.

    Return only the structured output.
    """;

    private static readonly BinaryData JudgmentSchema = BinaryData.FromString("""
    {
      "type": "object",
      "additionalProperties": false,
      "properties": {
        "shouldBeAllowed": {
          "type": "boolean",
          "description": "True when the bash command is reasonable to proceed to human approval; false when it should be blocked before asking the user."
        },
        "reason": {
          "type": "string",
          "description": "Short explanation for the decision."
        }
      },
      "required": ["shouldBeAllowed", "reason"]
    }
    """);

    private static readonly ChatResponseFormat JudgmentResponseFormat =
        ChatResponseFormat.CreateJsonSchemaFormat(
            "bash_command_judgment",
            JudgmentSchema,
            "Decision about whether a Bash command should proceed to human approval.",
            jsonSchemaIsStrict: true);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ChatClient _chatClient;
    private readonly DebugLogger _debugLogger;
    private readonly string _model;
    private readonly string _rootDirectory;

    public BashCommandJudge(string apiKey, string model, string rootDirectory, DebugLogger debugLogger)
    {
        _chatClient = new OpenAIClient(apiKey).GetChatClient(model);
        _debugLogger = debugLogger;
        _model = model;
        _rootDirectory = rootDirectory;
    }

    public async Task<ToolJudgeDecision> JudgeAsync(
        ToolPermissionRequest request,
        CancellationToken cancellationToken)
    {
        var userPrompt = CreateUserPrompt(request);
        _debugLogger.LogLlmRequest(
            "bash judge",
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
                ResponseFormat = JudgmentResponseFormat,
                MaxOutputTokenCount = 500
            },
            cancellationToken);

        var responseJson = completion.Value.Content.Count > 0
            ? completion.Value.Content[0].Text
            : string.Empty;
        var judgment = JsonSerializer.Deserialize<BashCommandJudgment>(responseJson, JsonOptions);

        if (judgment is null || string.IsNullOrWhiteSpace(judgment.Reason))
        {
            return new ToolJudgeDecision(false, "Judge returned an invalid structured output.");
        }

        return new ToolJudgeDecision(judgment.ShouldBeAllowed, judgment.Reason);
    }

    private string CreateUserPrompt(ToolPermissionRequest request)
    {
        return $"""
        Evaluate this Bash tool call.

        Mutation root directory:
        {_rootDirectory}

        Tool arguments:
        {FormatArguments(request.Arguments)}
        """;
    }

    private static string FormatArguments(IReadOnlyDictionary<string, object?> arguments)
    {
        var builder = new StringBuilder();
        foreach (var argument in arguments)
        {
            builder.Append(argument.Key);
            builder.Append(": ");
            builder.AppendLine(FormatValue(argument.Value));
        }

        return builder.ToString().TrimEnd();
    }

    private static string FormatValue(object? value)
    {
        return value switch
        {
            null => "null",
            JsonElement json => json.ToString(),
            _ => value.ToString() ?? string.Empty
        };
    }

    private sealed record BashCommandJudgment(
        [property: JsonPropertyName("shouldBeAllowed")] bool ShouldBeAllowed,
        [property: JsonPropertyName("reason")] string Reason);
}
