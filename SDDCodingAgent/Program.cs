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
        Path.Combine(rootDirectory, harnessDirectoryName),
        ResolveSkillsDirectory()
    );

    var loop = new AgentLoop(options);
    await loop.RunConversationAsync();

    return 0;
}

static string? ResolveSkillsDirectory()
{
    var configuredPath = Environment.GetEnvironmentVariable("AGENT_SKILLS_DIR");
    if (!string.IsNullOrWhiteSpace(configuredPath))
    {
        return Path.GetFullPath(configuredPath);
    }

    return FindDirectoryInCurrentOrAncestor(Directory.GetCurrentDirectory(), "skills")
        ?? FindDirectoryInCurrentOrAncestor(AppContext.BaseDirectory, "skills");
}

static string? FindDirectoryInCurrentOrAncestor(string startDirectory, string directoryName)
{
    var directory = new DirectoryInfo(startDirectory);
    while (directory is not null)
    {
        var candidate = Path.Combine(directory.FullName, directoryName);
        if (Directory.Exists(candidate))
        {
            return candidate;
        }

        directory = directory.Parent;
    }

    return null;
}
