using Microsoft.Data.Sqlite;
using System.Globalization;

internal sealed record StoredSession(
    long Id,
    string Title,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    int MessageCount);

internal sealed record StoredMessage(
    long Id,
    long SessionId,
    string Role,
    string Content,
    DateTimeOffset CreatedAt);

internal sealed class SessionStore
{
    private const string DatabaseFileName = "sessions.sqlite";

    private readonly string _harnessDirectory;

    public SessionStore(string harnessDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(harnessDirectory);

        _harnessDirectory = Path.GetFullPath(harnessDirectory);
        DatabasePath = Path.Combine(_harnessDirectory, DatabaseFileName);
    }

    public string DatabasePath { get; }

    public void Initialize()
    {
        Directory.CreateDirectory(_harnessDirectory);

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS sessions (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                title TEXT NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS messages (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id INTEGER NOT NULL,
                role TEXT NOT NULL,
                content TEXT NOT NULL,
                created_at TEXT NOT NULL,
                FOREIGN KEY (session_id) REFERENCES sessions(id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_messages_session_id_id
                ON messages(session_id, id);
            """;
        command.ExecuteNonQuery();
    }

    public long CreateSession(string title)
    {
        var now = FormatTimestamp(DateTimeOffset.UtcNow);

        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        using var insertCommand = connection.CreateCommand();
        insertCommand.Transaction = transaction;
        insertCommand.CommandText = """
            INSERT INTO sessions (title, created_at, updated_at)
            VALUES ($title, $createdAt, $updatedAt);
            """;
        insertCommand.Parameters.AddWithValue("$title", string.IsNullOrWhiteSpace(title) ? "Untitled session" : title);
        insertCommand.Parameters.AddWithValue("$createdAt", now);
        insertCommand.Parameters.AddWithValue("$updatedAt", now);
        insertCommand.ExecuteNonQuery();

        using var idCommand = connection.CreateCommand();
        idCommand.Transaction = transaction;
        idCommand.CommandText = "SELECT last_insert_rowid();";
        var id = (long)(idCommand.ExecuteScalar() ?? throw new InvalidOperationException("SQLite did not return a session id."));

        transaction.Commit();
        return id;
    }

    public void AddMessage(long sessionId, string role, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);

        var now = FormatTimestamp(DateTimeOffset.UtcNow);

        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        using var insertCommand = connection.CreateCommand();
        insertCommand.Transaction = transaction;
        insertCommand.CommandText = """
            INSERT INTO messages (session_id, role, content, created_at)
            VALUES ($sessionId, $role, $content, $createdAt);
            """;
        insertCommand.Parameters.AddWithValue("$sessionId", sessionId);
        insertCommand.Parameters.AddWithValue("$role", role);
        insertCommand.Parameters.AddWithValue("$content", content);
        insertCommand.Parameters.AddWithValue("$createdAt", now);
        insertCommand.ExecuteNonQuery();

        using var updateCommand = connection.CreateCommand();
        updateCommand.Transaction = transaction;
        updateCommand.CommandText = """
            UPDATE sessions
            SET updated_at = $updatedAt
            WHERE id = $sessionId;
            """;
        updateCommand.Parameters.AddWithValue("$updatedAt", now);
        updateCommand.Parameters.AddWithValue("$sessionId", sessionId);
        updateCommand.ExecuteNonQuery();

        transaction.Commit();
    }

    public StoredSession? GetSession(long sessionId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT sessions.id, sessions.title, sessions.created_at, sessions.updated_at, COUNT(messages.id)
            FROM sessions
            LEFT JOIN messages ON messages.session_id = sessions.id
            WHERE sessions.id = $sessionId
            GROUP BY sessions.id, sessions.title, sessions.created_at, sessions.updated_at;
            """;
        command.Parameters.AddWithValue("$sessionId", sessionId);

        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadSession(reader) : null;
    }

    public IReadOnlyList<StoredSession> ListSessions(int limit = 20)
    {
        if (limit <= 0)
        {
            return [];
        }

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT sessions.id, sessions.title, sessions.created_at, sessions.updated_at, COUNT(messages.id)
            FROM sessions
            LEFT JOIN messages ON messages.session_id = sessions.id
            GROUP BY sessions.id, sessions.title, sessions.created_at, sessions.updated_at
            ORDER BY sessions.updated_at DESC, sessions.id DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);

        using var reader = command.ExecuteReader();
        var sessions = new List<StoredSession>();
        while (reader.Read())
        {
            sessions.Add(ReadSession(reader));
        }

        return sessions;
    }

    public IReadOnlyList<StoredMessage> GetMessages(long sessionId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, session_id, role, content, created_at
            FROM messages
            WHERE session_id = $sessionId
            ORDER BY id;
            """;
        command.Parameters.AddWithValue("$sessionId", sessionId);

        using var reader = command.ExecuteReader();
        var messages = new List<StoredMessage>();
        while (reader.Read())
        {
            messages.Add(new StoredMessage(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetString(3),
                ParseTimestamp(reader.GetString(4))));
        }

        return messages;
    }

    private SqliteConnection OpenConnection()
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath
        }.ToString();

        var connection = new SqliteConnection(connectionString);
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys = ON;";
        command.ExecuteNonQuery();

        return connection;
    }

    private static StoredSession ReadSession(SqliteDataReader reader)
    {
        return new StoredSession(
            reader.GetInt64(0),
            reader.GetString(1),
            ParseTimestamp(reader.GetString(2)),
            ParseTimestamp(reader.GetString(3)),
            checked((int)reader.GetInt64(4)));
    }

    private static string FormatTimestamp(DateTimeOffset value)
    {
        return value.ToString("O", CultureInfo.InvariantCulture);
    }

    private static DateTimeOffset ParseTimestamp(string value)
    {
        return DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    }
}
