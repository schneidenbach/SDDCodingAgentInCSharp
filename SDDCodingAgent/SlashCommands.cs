internal enum SlashCommandAction
{
    ClearContext
}

internal sealed record SlashCommand(string Name, string Description, SlashCommandAction Action);

internal static class SlashCommands
{
    public static IReadOnlyList<SlashCommand> All { get; } =
    [
        new SlashCommand("/new", "Clear context and start a new conversation.", SlashCommandAction.ClearContext),
        new SlashCommand("/clear", "Clear context and start a new conversation.", SlashCommandAction.ClearContext)
    ];

    public static IReadOnlyList<SlashCommand> GetSuggestions(string input)
    {
        if (!input.StartsWith("/", StringComparison.Ordinal))
        {
            return [];
        }

        return All
            .Where(command => command.Name.StartsWith(input, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public static bool TryGet(string input, out SlashCommand command)
    {
        var commandName = input.Trim();
        command = All.FirstOrDefault(command =>
            command.Name.Equals(commandName, StringComparison.OrdinalIgnoreCase))!;

        return command is not null;
    }
}
