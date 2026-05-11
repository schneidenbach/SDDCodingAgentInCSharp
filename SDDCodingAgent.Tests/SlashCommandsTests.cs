using Xunit;

public sealed class SlashCommandsTests
{
    [Fact]
    public void GetSuggestions_ReturnsCommandsForSlash()
    {
        var suggestions = SlashCommands.GetSuggestions("/");

        Assert.Contains(suggestions, command => command.Name == "/new");
        Assert.Contains(suggestions, command => command.Name == "/clear");
        Assert.Contains(suggestions, command => command.Name == "/resume");
        Assert.Contains(suggestions, command => command.Name == "/compact");
        Assert.Contains(suggestions, command => command.Name == "/debug");
    }

    [Fact]
    public void GetSuggestions_FiltersByPrefix()
    {
        var suggestions = SlashCommands.GetSuggestions("/cl");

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

    [Fact]
    public void TryParse_ReturnsCommandAndArguments()
    {
        var found = SlashCommands.TryParse("/resume 42", out var command, out var arguments);

        Assert.True(found);
        Assert.Equal(SlashCommandAction.ResumeSession, command.Action);
        Assert.Equal("42", arguments);
    }

    [Fact]
    public void GetSuggestions_UsesCommandNameWhenArgumentsArePresent()
    {
        var suggestions = SlashCommands.GetSuggestions("/resume 42");

        Assert.Single(suggestions);
        Assert.Equal("/resume", suggestions[0].Name);
    }

    [Fact]
    public void TryParse_MatchesCompactCommand()
    {
        var found = SlashCommands.TryParse("/compact", out var command, out var arguments);

        Assert.True(found);
        Assert.Equal(SlashCommandAction.CompactSession, command.Action);
        Assert.Empty(arguments);
    }

    [Fact]
    public void TryParse_MatchesDebugCommandWithArguments()
    {
        var found = SlashCommands.TryParse("/debug on", out var command, out var arguments);

        Assert.True(found);
        Assert.Equal(SlashCommandAction.ToggleDebug, command.Action);
        Assert.Equal("on", arguments);
    }
}
