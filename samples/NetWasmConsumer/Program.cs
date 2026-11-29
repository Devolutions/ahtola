using Ahtola;
using Ahtola.Data.Sqlite;

// NetWasm consumer probe. NetWasm (https://www.netwasm.com/) compiles the reachable program
// ahead of time to a WASI 0.3 WebAssembly component: no threads, no runtime reflection, and file
// access only inside directories the host preopens. Every check below runs inside that component;
// scripts/Invoke-NetWasmConsumer.ps1 builds it and requires the "PASS: netwasm-consumer" line.
var checks = new (string Name, Func<Task> Run)[]
{
    ("in-memory multi-statement facade", InMemoryMultiStatementAsync),
    ("parameters and typed reader", ParametersAndTypedReaderAsync),
    ("transactions commit and rollback", TransactionsAsync),
    ("async ADO.NET surface", AsyncSurfaceAsync),
    ("core AhtolaConnection", CoreConnectionAsync),
    ("file-backed database survives reopen", FileBackedDatabaseAsync),
    ("JSON and aggregate functions", JsonAndAggregatesAsync),
    ("WAL journal mode with checkpoint", WalJournalModeAsync),
    ("two connections share one file", TwoConnectionsAsync),
    ("AEGIS-256 encrypted database", () => EncryptedDatabaseAsync("Aegis256")),
    ("AES-256-GCM encrypted database", () => EncryptedDatabaseAsync("Aes256Gcm")),
};

Console.WriteLine(
    $"platform: wasi={OperatingSystem.IsWasi()} browser={OperatingSystem.IsBrowser()} "
    + $"linux={OperatingSystem.IsLinux()} windows={OperatingSystem.IsWindows()} macos={OperatingSystem.IsMacOS()} "
    + $"64bit={Environment.Is64BitProcess} os='{System.Runtime.InteropServices.RuntimeInformation.OSDescription}'");

var failures = 0;
foreach (var (name, run) in checks)
{
    try
    {
        await run();
        Console.WriteLine($"ok   {name}");
    }
    catch (Exception exception)
    {
        failures++;
        Console.WriteLine($"FAIL {name}: {exception}");
    }
}

if (failures != 0)
{
    Console.WriteLine($"FAIL: netwasm-consumer ({failures} of {checks.Length} checks failed)");
    return 1;
}

Console.WriteLine("PASS: netwasm-consumer");
return 0;

static Task InMemoryMultiStatementAsync()
{
    using var connection = new SqliteConnection("Data Source=:memory:");
    connection.Open();
    using var command = connection.CreateCommand();
    // Multi-statement command text runs through the facade's local statement batch, which must
    // not touch System.Data.Common.DbBatch: NetWasm does not ship it.
    command.CommandText = """
        CREATE TABLE t(id INTEGER PRIMARY KEY, name TEXT NOT NULL);
        INSERT INTO t(name) VALUES ('a'), ('b'), ('c');
        SELECT group_concat(name, ',') FROM (SELECT name FROM t ORDER BY id);
        """;
    Expect(command.ExecuteScalar() as string, "a,b,c");
    return Task.CompletedTask;
}

static Task ParametersAndTypedReaderAsync()
{
    using var connection = new SqliteConnection("Data Source=:memory:");
    connection.Open();
    Execute(connection, "CREATE TABLE item(id INTEGER PRIMARY KEY, label TEXT, price REAL, payload BLOB, note TEXT);");

    using (var insert = connection.CreateCommand())
    {
        insert.CommandText = "INSERT INTO item(label, price, payload, note) VALUES ($label, $price, $payload, $note);";
        insert.Parameters.AddWithValue("$label", "keyboard");
        insert.Parameters.AddWithValue("$price", 49.5);
        insert.Parameters.AddWithValue("$payload", new byte[] { 1, 2, 3 });
        insert.Parameters.AddWithValue("$note", DBNull.Value);
        Expect(insert.ExecuteNonQuery(), 1);
    }

    using var select = connection.CreateCommand();
    select.CommandText = "SELECT id, label, price, payload, note FROM item WHERE label = @label;";
    select.Parameters.AddWithValue("@label", "keyboard");
    using var reader = select.ExecuteReader();
    if (!reader.Read())
        throw new InvalidOperationException("No row was returned.");
    Expect(reader.GetInt64(0), 1L);
    Expect(reader.GetString(1), "keyboard");
    Expect(reader.GetDouble(2), 49.5);
    Expect(Convert.ToHexString((byte[])reader.GetValue(3)), "010203");
    Expect(reader.IsDBNull(4), true);
    Expect(reader.GetFieldType(1), typeof(string));
    Expect(reader.Read(), false);
    return Task.CompletedTask;
}

static Task TransactionsAsync()
{
    using var connection = new SqliteConnection("Data Source=:memory:");
    connection.Open();
    Execute(connection, "CREATE TABLE ledger(amount INTEGER NOT NULL);");

    using (var transaction = connection.BeginTransaction())
    {
        Execute(connection, "INSERT INTO ledger VALUES (10), (20);", transaction);
        transaction.Commit();
    }

    using (var transaction = connection.BeginTransaction())
    {
        Execute(connection, "INSERT INTO ledger VALUES (1000);", transaction);
        transaction.Rollback();
    }

    Expect(Scalar<long>(connection, "SELECT sum(amount) FROM ledger;"), 30L);
    return Task.CompletedTask;
}

static async Task AsyncSurfaceAsync()
{
    await using var connection = new SqliteConnection("Data Source=:memory:");
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = "CREATE TABLE n(v INTEGER); INSERT INTO n VALUES (1), (2), (3);";
    await command.ExecuteNonQueryAsync();

    command.CommandText = "SELECT v FROM n ORDER BY v DESC;";
    await using var reader = await command.ExecuteReaderAsync();
    var values = new List<long>();
    while (await reader.ReadAsync())
        values.Add(reader.GetInt64(0));
    Expect(string.Join(",", values), "3,2,1");
}

static Task CoreConnectionAsync()
{
    using var connection = new AhtolaConnection("Data Source=:memory:;Mode=Memory");
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "CREATE TABLE k(v TEXT);";
    command.ExecuteNonQuery();
    command.CommandText = "INSERT INTO k VALUES ('core');";
    command.ExecuteNonQuery();
    command.CommandText = "SELECT v FROM k;";
    Expect(command.ExecuteScalar() as string, "core");
    return Task.CompletedTask;
}

static Task FileBackedDatabaseAsync()
{
    // NetWasm only reaches directories the host preopens. `dotnet run` (the Node host) grants a
    // private temp directory; under wasmtime pass `--dir` for it.
    var path = NewDatabasePath();
    foreach (var stale in new[] { path, path + "-journal", path + "-wal", path + "-shm" })
    {
        if (File.Exists(stale))
            File.Delete(stale);
    }

    using (var connection = new SqliteConnection($"Data Source={path}"))
    {
        connection.Open();
        Execute(connection, "CREATE TABLE persisted(v TEXT); INSERT INTO persisted VALUES ('durable');");
    }

    using (var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly"))
    {
        connection.Open();
        Expect(Scalar<string>(connection, "SELECT v FROM persisted;"), "durable");
    }

    // The file must be a real SQLite database image, not a private format.
    using var stream = File.OpenRead(path);
    var header = new byte[16];
    stream.ReadExactly(header);
    Expect(System.Text.Encoding.ASCII.GetString(header, 0, 15), "SQLite format 3");
    return Task.CompletedTask;
}

static Task JsonAndAggregatesAsync()
{
    using var connection = new SqliteConnection("Data Source=:memory:");
    connection.Open();
    Expect(
        Scalar<string>(connection, "SELECT json_extract('{\"a\":{\"b\":[1,2,42]}}', '$.a.b[2]');")?.ToString(),
        "42");
    Expect(
        Scalar<long>(connection, "WITH RECURSIVE s(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM s WHERE x < 100) SELECT sum(x) FROM s;"),
        5050L);
    Expect(Scalar<string>(connection, "SELECT upper('netwasm') || printf('-%03d', 7);"), "NETWASM-007");
    return Task.CompletedTask;
}

static Task WalJournalModeAsync()
{
    var path = NewDatabasePath();
    using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
    {
        connection.Open();
        Expect(Scalar<string>(connection, "PRAGMA journal_mode=WAL;"), "wal");
        Execute(connection, "CREATE TABLE w(v INTEGER); INSERT INTO w VALUES (1), (2), (3);");
        Expect(File.Exists(path + "-wal"), true);
        Execute(connection, "PRAGMA wal_checkpoint(TRUNCATE);");
        Execute(connection, "INSERT INTO w VALUES (4);");
    }

    using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
    {
        connection.Open();
        Expect(Scalar<long>(connection, "SELECT sum(v) FROM w;"), 10L);
        Expect(Scalar<string>(connection, "PRAGMA integrity_check;"), "ok");
    }

    return Task.CompletedTask;
}

static Task TwoConnectionsAsync()
{
    // NetWasm components are single-threaded and WASI has no advisory file locks, so Ahtola
    // coordinates the connections of one instance through a process-local lock table.
    var path = NewDatabasePath();
    using var first = new SqliteConnection($"Data Source={path};Pooling=False;Default Timeout=1");
    using var second = new SqliteConnection($"Data Source={path};Pooling=False;Default Timeout=1");
    first.Open();
    second.Open();
    Execute(first, "CREATE TABLE shared(v TEXT); INSERT INTO shared VALUES ('from-first');");
    Expect(Scalar<string>(second, "SELECT v FROM shared;"), "from-first");

    // A write transaction on one connection must exclude a writer on the other.
    using (var transaction = first.BeginTransaction())
    {
        Execute(first, "INSERT INTO shared VALUES ('pending');", transaction);
        var blocked = false;
        try
        {
            using var competing = second.CreateCommand();
            competing.CommandText = "INSERT INTO shared VALUES ('competing');";
            competing.CommandTimeout = 1;
            competing.ExecuteNonQuery();
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode is 5 or 6)
        {
            blocked = true;
        }

        Expect(blocked, true);
        transaction.Commit();
    }

    Expect(Scalar<long>(second, "SELECT count(*) FROM shared;"), 2L);
    return Task.CompletedTask;
}

static Task EncryptedDatabaseAsync(string cipher)
{
    var path = NewDatabasePath();
    var key = Convert.ToHexString(Enumerable.Range(1, 32).Select(static value => (byte)value).ToArray());
    var connectionString = $"Data Source={path};Pooling=False;Encryption Cipher={cipher};Encryption Key={key}";
    using (var connection = new SqliteConnection(connectionString))
    {
        connection.Open();
        Execute(connection, "CREATE TABLE secret(v TEXT); INSERT INTO secret VALUES ('classified');");
    }

    using (var connection = new SqliteConnection(connectionString))
    {
        connection.Open();
        Expect(Scalar<string>(connection, "SELECT v FROM secret;"), "classified");
    }

    // The plaintext must not reach the file.
    var image = File.ReadAllBytes(path);
    Expect(image.AsSpan().IndexOf("classified"u8) < 0, true);
    return Task.CompletedTask;
}

static string NewDatabasePath()
    => Path.Combine(Path.GetTempPath(), $"ahtola-netwasm-{Guid.NewGuid():N}.db");

static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
{
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = sql;
    command.ExecuteNonQuery();
}

static T? Scalar<T>(SqliteConnection connection, string sql)
{
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    var value = command.ExecuteScalar();
    return value is null or DBNull ? default : (T)Convert.ChangeType(value, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
}

static void Expect<T>(T actual, T expected)
{
    if (!EqualityComparer<T>.Default.Equals(actual, expected))
        throw new InvalidOperationException($"Expected '{expected}', got '{actual}'.");
}
