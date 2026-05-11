internal sealed record DebugMessage(string Role, string Content);

internal sealed class DebugLogger
{
    public bool IsEnabled { get; private set; }

    public void SetEnabled(bool enabled)
    {
        IsEnabled = enabled;
    }

    public void LogLlmRequest(string name, string model, IEnumerable<DebugMessage> messages)
    {
        if (!IsEnabled)
        {
            return;
        }

        Console.WriteLine();
        Console.WriteLine($"[debug] LLM request: {name}");
        Console.WriteLine($"[debug] model: {model}");

        var index = 0;
        foreach (var message in messages)
        {
            Console.WriteLine($"[debug] message {index}: {message.Role}");
            Console.WriteLine("[debug] ----- begin -----");
            Console.WriteLine(message.Content);
            Console.WriteLine("[debug] ----- end -----");
            index++;
        }
    }
}
