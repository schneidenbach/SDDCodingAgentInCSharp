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

        store.AddMessage(sessionId, "user", "hello");
        store.AddMessage(sessionId, "assistant", "hi");

        var messages = store.GetMessages(sessionId);
        Assert.Collection(
            messages,
            message =>
            {
                Assert.Equal("user", message.Role);
                Assert.Equal("hello", message.Content);
            },
            message =>
            {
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

    private SessionStore CreateInitializedStore()
    {
        var store = new SessionStore(_directory);
        store.Initialize();
        return store;
    }
}
