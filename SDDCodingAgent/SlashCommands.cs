internal enum SlashCommandAction
{
    ClearContext,
    ResumeSession,
    CompactSession,
    ToggleDebug
}

internal sealed record SlashCommand(string Name, string Description, SlashCommandAction Action);

internal static class SlashCommands
{
    public static IReadOnlyList<SlashCommand> All { get; } =
    [
        new SlashCommand("/new", "Clear context and start a new conversation.", SlashCommandAction.ClearContext),
        new SlashCommand("/clear", "Clear context and start a new conversation.", SlashCommandAction.ClearContext),
        new SlashCommand("/resume", "Resume a saved conversation.", SlashCommandAction.ResumeSession),
        new SlashCommand("/compact", "Compact the current conversation.", SlashCommandAction.CompactSession),
        new SlashCommand("/debug", "Toggle LLM request logging.", SlashCommandAction.ToggleDebug)
    ];

    public static IReadOnlyList<SlashCommand> GetSuggestions(
        string input,
        IReadOnlyList<SlashCommand>? commands = null)
    {
        if (!input.StartsWith("/", StringComparison.Ordinal))
        {
            return [];
        }

        var commandName = GetCommandName(input);
        return (commands ?? All)
            .Where(command => command.Name.StartsWith(commandName, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public static bool TryGet(string input, out SlashCommand command)
    {
        var commandName = input.Trim();
        command = All.FirstOrDefault(command =>
            command.Name.Equals(commandName, StringComparison.OrdinalIgnoreCase))!;

        return command is not null;
    }

    public static bool TryParse(string input, out SlashCommand command, out string arguments)
    {
        var trimmed = input.Trim();
        var commandName = GetCommandName(trimmed);
        arguments = trimmed.Length > commandName.Length
            ? trimmed[commandName.Length..].Trim()
            : string.Empty;

        command = All.FirstOrDefault(command =>
            command.Name.Equals(commandName, StringComparison.OrdinalIgnoreCase))!;

        return command is not null;
    }

    private static string GetCommandName(string input)
    {
        var trimmed = input.TrimStart();
        for (var index = 0; index < trimmed.Length; index++)
        {
            if (char.IsWhiteSpace(trimmed[index]))
            {
                return trimmed[..index];
            }
        }

        return trimmed;
    }
}
