const string RootDirectory = "/Users/spencer/coding-agent-demo";
const string HarnessDirectoryName = ".coding-harness-demo";

return await RunAsync(RootDirectory, HarnessDirectoryName);

static async Task<int> RunAsync(string rootDirectory, string harnessDirectoryName)
{
    var apiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
    if (string.IsNullOrWhiteSpace(apiKey))
    {
        Console.Error.WriteLine("Set OPENAI_API_KEY before running the agent.");
        return 1;
    }

    var options = new AgentLoopOptions(
        apiKey,
        Environment.GetEnvironmentVariable("OPENAI_MODEL") ?? "gpt-5.5",
        rootDirectory,
        Path.Combine(rootDirectory, harnessDirectoryName)
    );

    var loop = new AgentLoop(options);
    await loop.RunConversationAsync();

    return 0;
}
