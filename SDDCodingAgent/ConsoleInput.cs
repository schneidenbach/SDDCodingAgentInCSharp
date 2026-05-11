using System.Text;

internal static class ConsoleInput
{
    private const string Prompt = "> ";

    public static string? ReadLineWithSlashCommands(IReadOnlyList<SlashCommand> slashCommands)
    {
        Console.Write(Prompt);

        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            return Console.ReadLine();
        }

        try
        {
            return ReadInteractiveLine(slashCommands);
        }
        catch (IOException)
        {
            return Console.ReadLine();
        }
        catch (InvalidOperationException)
        {
            return Console.ReadLine();
        }
    }

    private static string ReadInteractiveLine(IReadOnlyList<SlashCommand> slashCommands)
    {
        var input = new StringBuilder();
        var inputTop = Console.CursorTop;
        var previousSuggestionLineCount = 0;

        Render(input.ToString(), slashCommands, inputTop, ref previousSuggestionLineCount);

        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                ClearSuggestions(inputTop, previousSuggestionLineCount);
                Console.SetCursorPosition(0, inputTop + 1);
                return input.ToString();
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (input.Length > 0)
                {
                    input.Length--;
                    Render(input.ToString(), slashCommands, inputTop, ref previousSuggestionLineCount);
                }

                continue;
            }

            if (!char.IsControl(key.KeyChar))
            {
                input.Append(key.KeyChar);
                Render(input.ToString(), slashCommands, inputTop, ref previousSuggestionLineCount);
            }
        }
    }

    private static void Render(
        string input,
        IReadOnlyList<SlashCommand> slashCommands,
        int inputTop,
        ref int previousSuggestionLineCount)
    {
        var suggestions = input.StartsWith("/", StringComparison.Ordinal)
            ? slashCommands
                .Where(command => command.Name.StartsWith(input, StringComparison.OrdinalIgnoreCase))
                .ToList()
            : [];

        Console.SetCursorPosition(0, inputTop);
        ClearCurrentLine();
        Console.Write(Prompt);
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
        Console.SetCursorPosition(Prompt.Length + input.Length, inputTop);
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
