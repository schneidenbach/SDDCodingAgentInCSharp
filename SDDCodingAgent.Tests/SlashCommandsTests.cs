using Xunit;

public sealed class SlashCommandsTests
{
    [Fact]
    public void GetSuggestions_ReturnsCommandsForSlash()
    {
        var suggestions = SlashCommands.GetSuggestions("/");

        Assert.Contains(suggestions, command => command.Name == "/new");
        Assert.Contains(suggestions, command => command.Name == "/clear");
    }

    [Fact]
    public void GetSuggestions_FiltersByPrefix()
    {
        var suggestions = SlashCommands.GetSuggestions("/c");

        Assert.Single(suggestions);
        Assert.Equal("/clear", suggestions[0].Name);
    }

    [Fact]
    public void TryGet_MatchesKnownCommandCaseInsensitively()
    {
        var found = SlashCommands.TryGet("/NEW", out var command);

        Assert.True(found);
        Assert.Equal(SlashCommandAction.ClearContext, command.Action);
    }

    [Fact]
    public void TryGet_RejectsUnknownCommand()
    {
        var found = SlashCommands.TryGet("/nope", out _);

        Assert.False(found);
    }
}
