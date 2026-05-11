

var apiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
if (string.IsNullOrWhiteSpace(apiKey))
{
    Console.Error.WriteLine("Set OPENAI_API_KEY before running the agent.");
    return 1;
}

var options = new AgentLoopOptions(
    apiKey,
    Environment.GetEnvironmentVariable("OPENAI_MODEL") ?? "gpt-5.5");

var loop = new AgentLoop(options);
await loop.RunConversationAsync();

return 0;