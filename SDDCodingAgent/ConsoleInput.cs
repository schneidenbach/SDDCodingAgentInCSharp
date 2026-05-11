using System.Text;

internal sealed record ConsoleInputResult(string? Text, bool IsPlanMode);

internal static class ConsoleInput
{
    public static string? ReadLineWithSlashCommands(IReadOnlyList<SlashCommand> slashCommands)
    {
        return ReadLineWithSlashCommands(slashCommands, isPlanMode: false).Text;
    }

    public static ConsoleInputResult ReadLineWithSlashCommands(
        IReadOnlyList<SlashCommand> slashCommands,
        bool isPlanMode)
    {
        Console.Write(GetPrompt(isPlanMode));

        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            return new ConsoleInputResult(Console.ReadLine(), isPlanMode);
        }

        try
        {
            return ReadInteractiveLine(slashCommands, isPlanMode);
        }
        catch (IOException)
        {
            return new ConsoleInputResult(Console.ReadLine(), isPlanMode);
        }
        catch (InvalidOperationException)
        {
            return new ConsoleInputResult(Console.ReadLine(), isPlanMode);
        }
    }

    private static ConsoleInputResult ReadInteractiveLine(
        IReadOnlyList<SlashCommand> slashCommands,
        bool isPlanMode)
    {
        var input = new StringBuilder();
        var inputTop = Console.CursorTop;
        var previousSuggestionLineCount = 0;

        Render(input.ToString(), slashCommands, isPlanMode, inputTop, ref previousSuggestionLineCount);

        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                ClearSuggestions(inputTop, previousSuggestionLineCount);
                Console.SetCursorPosition(0, inputTop + 1);
                return new ConsoleInputResult(input.ToString(), isPlanMode);
            }

            if (key.Key == ConsoleKey.Tab)
            {
                isPlanMode = !isPlanMode;
                Render(input.ToString(), slashCommands, isPlanMode, inputTop, ref previousSuggestionLineCount);
                continue;
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (input.Length > 0)
                {
                    input.Length--;
                    Render(input.ToString(), slashCommands, isPlanMode, inputTop, ref previousSuggestionLineCount);
                }

                continue;
            }

            if (!char.IsControl(key.KeyChar))
            {
                input.Append(key.KeyChar);
                Render(input.ToString(), slashCommands, isPlanMode, inputTop, ref previousSuggestionLineCount);
            }
        }
    }

    private static void Render(
        string input,
        IReadOnlyList<SlashCommand> slashCommands,
        bool isPlanMode,
        int inputTop,
        ref int previousSuggestionLineCount)
    {
        var prompt = GetPrompt(isPlanMode);
        var suggestions = SlashCommands.GetSuggestions(input, slashCommands);

        Console.SetCursorPosition(0, inputTop);
        ClearCurrentLine();
        Console.Write(prompt);
        Console.Write(input);

        var suggestionLineCount = suggestions.Count;
        for (var index = 0; index < Math.Max(previousSuggestionLineCount, suggestionLineCount); index++)
        {
            Console.SetCursorPosition(0, inputTop + index + 1);
            ClearCurrentLine();

            if (index < suggestions.Count)
            {
                Console.Write($"  {suggestions[index].Name,-8} {suggestions[index].Description}");
            }
        }

        previousSuggestionLineCount = suggestionLineCount;
        Console.SetCursorPosition(prompt.Length + input.Length, inputTop);
    }

    private static string GetPrompt(bool isPlanMode)
    {
        return isPlanMode ? "plan> " : "> ";
    }

    private static void ClearSuggestions(int inputTop, int previousSuggestionLineCount)
    {
        for (var index = 0; index < previousSuggestionLineCount; index++)
        {
            Console.SetCursorPosition(0, inputTop + index + 1);
            ClearCurrentLine();
        }
    }

    private static void ClearCurrentLine()
    {
        var width = Math.Max(Console.BufferWidth - 1, 1);
        Console.Write(new string(' ', width));
        Console.SetCursorPosition(0, Console.CursorTop);
    }
}
