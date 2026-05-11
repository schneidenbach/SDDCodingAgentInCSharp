using Xunit;

public sealed class SessionStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        $"sdd-coding-agent-session-tests-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void Initialize_CreatesSqliteDatabaseInHarnessDirectory()
    {
        var store = new SessionStore(_directory);

        store.Initialize();

        Assert.Equal(Path.Combine(_directory, "sessions.sqlite"), store.DatabasePath);
        Assert.True(File.Exists(store.DatabasePath));
    }

    [Fact]
    public void CreateSession_StoresSessionMetadata()
    {
        var store = CreateInitializedStore();

        var sessionId = store.CreateSession("Test session");

        var session = store.GetSession(sessionId);
        Assert.NotNull(session);
        Assert.Equal(sessionId, session.Id);
        Assert.Equal("Test session", session.Title);
        Assert.Equal(0, session.MessageCount);
    }

    [Fact]
    public void AddMessage_StoresMessagesInOrderAndUpdatesCount()
    {
        var store = CreateInitializedStore();
        var sessionId = store.CreateSession("Test session");

        var firstMessageId = store.AddMessage(sessionId, "user", "hello");
        var secondMessageId = store.AddMessage(sessionId, "assistant", "hi");

        var messages = store.GetMessages(sessionId);
        Assert.Collection(
            messages,
            message =>
            {
                Assert.Equal(firstMessageId, message.Id);
                Assert.Equal("user", message.Role);
                Assert.Equal("hello", message.Content);
            },
            message =>
            {
                Assert.Equal(secondMessageId, message.Id);
                Assert.Equal("assistant", message.Role);
                Assert.Equal("hi", message.Content);
            });

        var session = store.GetSession(sessionId);
        Assert.NotNull(session);
        Assert.Equal(2, session.MessageCount);
        Assert.True(session.UpdatedAt >= session.CreatedAt);
    }

    [Fact]
    public void ListSessions_ReturnsMostRecentSessions()
    {
        var store = CreateInitializedStore();
        var firstSessionId = store.CreateSession("First");
        var secondSessionId = store.CreateSession("Second");

        Thread.Sleep(20);
        store.AddMessage(firstSessionId, "user", "make first newer");

        var sessions = store.ListSessions();

        Assert.Equal(firstSessionId, sessions[0].Id);
        Assert.Contains(sessions, session => session.Id == secondSessionId);
    }

    [Fact]
    public void GetSession_ReturnsNullForMissingSession()
    {
        var store = CreateInitializedStore();

        var session = store.GetSession(123);

        Assert.Null(session);
    }

    [Fact]
    public void GetContextSinceLatestSummary_ReturnsAllMessagesWhenNoSummaryExists()
    {
        var store = CreateInitializedStore();
        var sessionId = store.CreateSession("Test session");
        store.AddMessage(sessionId, "user", "hello");
        store.AddMessage(sessionId, "assistant", "hi");

        var context = store.GetContextSinceLatestSummary(sessionId);

        Assert.Null(context.Summary);
        Assert.Equal(new[] { "hello", "hi" }, context.Messages.Select(message => message.Content));
    }

    [Fact]
    public void GetContextSinceLatestSummary_ReturnsLatestSummaryAndMessagesAfterIt()
    {
        var store = CreateInitializedStore();
        var sessionId = store.CreateSession("Test session");
        var firstMessageId = store.AddMessage(sessionId, "user", "old request");
        store.AddSummary(sessionId, firstMessageId, "old summary");
        store.AddMessage(sessionId, "assistant", "new response");

        var context = store.GetContextSinceLatestSummary(sessionId);

        Assert.NotNull(context.Summary);
        Assert.Equal("old summary", context.Summary.Content);
        Assert.Equal(firstMessageId, context.Summary.ThroughMessageId);
        Assert.Single(context.Messages);
        Assert.Equal("new response", context.Messages[0].Content);
    }

    [Fact]
    public void GetContextSinceLatestSummary_UsesNewestSummaryWhenMultipleExist()
    {
        var store = CreateInitializedStore();
        var sessionId = store.CreateSession("Test session");
        var firstMessageId = store.AddMessage(sessionId, "user", "old request");
        store.AddSummary(sessionId, firstMessageId, "first summary");
        var secondMessageId = store.AddMessage(sessionId, "assistant", "new response");
        store.AddSummary(sessionId, secondMessageId, "second summary");
        store.AddMessage(sessionId, "user", "after second");

        var context = store.GetContextSinceLatestSummary(sessionId);

        Assert.NotNull(context.Summary);
        Assert.Equal("second summary", context.Summary.Content);
        Assert.Equal(secondMessageId, context.Summary.ThroughMessageId);
        Assert.Single(context.Messages);
        Assert.Equal("after second", context.Messages[0].Content);
    }

    private SessionStore CreateInitializedStore()
    {
        var store = new SessionStore(_directory);
        store.Initialize();
        return store;
    }
}
