using System.Data;
using Lilmihe;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Lilmihe.Tests;

/// <summary>
/// A migrator is trusted with the one thing that has no undo, so the cases worth writing down are
/// the ones where it could lie: reporting a file as applied when it was not, applying one twice, or
/// ignoring a script that changed after the fact.
/// </summary>
public class MigrationHelperTests : IDisposable
{
    private readonly string _dir;
    private readonly string _scripts;
    private readonly string _dbPath;

    public MigrationHelperTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "Lilmihe_" + Guid.NewGuid().ToString("N"));
        _scripts = Path.Combine(_dir, "scripts");
        Directory.CreateDirectory(_scripts);
        _dbPath = Path.Combine(_dir, "test.db");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private SqliteConnection Connect() => new($"Data Source={_dbPath}");

    private void Script(string name, string sql) => File.WriteAllText(Path.Combine(_scripts, name), sql);

    private static async Task<long> Scalar(SqliteConnection connection, string sql)
    {
        var opened = connection.State != ConnectionState.Open;
        if (opened) await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync();

        if (opened) connection.Close();
        return Convert.ToInt64(value);
    }

    [Fact]
    public async Task AppliesScriptsInNameOrder()
    {
        // The second only works if the first already ran.
        Script("001_create.sql", "CREATE TABLE Cats (Name TEXT);");
        Script("002_insert.sql", "INSERT INTO Cats (Name) VALUES ('Mihe');");

        using var connection = Connect();
        var result = await new MigrationHelper(_scripts, connection).Migrate();

        Assert.True(result.Success, result.Error?.Message ?? result.Message);
        Assert.Equal(["001_create.sql", "002_insert.sql"], result.SuccessFiles);
        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM Cats;"));
    }

    /// <summary>
    /// Migrate() used to dispose the connection it was handed, which made the helper single-use and
    /// left the caller holding something dead.
    /// </summary>
    [Fact]
    public async Task TheSameHelperCanMigrateTwice()
    {
        Script("001_create.sql", "CREATE TABLE Cats (Name TEXT);");

        using var connection = Connect();
        var helper = new MigrationHelper(_scripts, connection);

        var first = await helper.Migrate();
        var second = await helper.Migrate();

        Assert.True(first.Success);
        Assert.True(second.Success);

        // And the second run reports what it did, not what the first one did.
        Assert.Single(first.SuccessFiles);
        Assert.Empty(second.SuccessFiles);
        Assert.Equal("Everything is up to date", second.Message);
    }

    [Fact]
    public async Task AConnectionOpenedByTheCallerIsLeftOpen()
    {
        Script("001_create.sql", "CREATE TABLE Cats (Name TEXT);");

        using var connection = Connect();
        await connection.OpenAsync();

        await new MigrationHelper(_scripts, connection).Migrate();

        Assert.Equal(ConnectionState.Open, connection.State);
    }

    [Fact]
    public async Task AFailingScriptIsRolledBackAndNotRecorded()
    {
        Script("001_create.sql", "CREATE TABLE Cats (Name TEXT);");
        Script("002_broken.sql", "INSERT INTO Cats (Name) VALUES ('Mihe'); INSERT INTO Ghosts (Name) VALUES ('Nope');");

        using var connection = Connect();
        var result = await new MigrationHelper(_scripts, connection).Migrate();

        Assert.False(result.Success);
        Assert.Equal("002_broken.sql", result.FailedFile);
        Assert.NotNull(result.Error);

        // The good half of the failed script must not survive, and the file must be retryable.
        Assert.Equal(0, await Scalar(connection, "SELECT COUNT(*) FROM Cats;"));
        Assert.Equal(0, await Scalar(connection, "SELECT COUNT(*) FROM Migrations WHERE Id = '002_broken.sql';"));
        Assert.Equal(["001_create.sql"], result.SuccessFiles);
    }

    /// <summary>Nothing to do is not an error — the tool used to exit -1 on an empty folder.</summary>
    [Fact]
    public async Task AnEmptyScriptsFolderIsNotAFailure()
    {
        using var connection = Connect();
        var result = await new MigrationHelper(_scripts, connection).Migrate();

        Assert.True(result.Success);
        Assert.Null(result.Error);
    }

    [Fact]
    public async Task AMissingScriptsFolderIsReportedNotThrown()
    {
        using var connection = Connect();
        var result = await new MigrationHelper(Path.Combine(_dir, "nowhere"), connection).Migrate();

        Assert.False(result.Success);
        Assert.NotNull(result.Error);
    }

    /// <summary>
    /// Without the checksum this is the quiet one: the edit looks like it went in, every existing
    /// database ignores it, and only the next fresh install disagrees.
    /// </summary>
    [Fact]
    public async Task AScriptEditedAfterBeingAppliedIsReported()
    {
        Script("001_create.sql", "CREATE TABLE Cats (Name TEXT);");

        using var connection = Connect();
        Assert.True((await new MigrationHelper(_scripts, connection).Migrate()).Success);

        Script("001_create.sql", "CREATE TABLE Cats (Name TEXT, Age INTEGER);");
        var result = await new MigrationHelper(_scripts, connection).Migrate();

        Assert.False(result.Success);
        Assert.Equal("001_create.sql", result.FailedFile);
        Assert.IsType<InvalidOperationException>(result.Error);
    }

    /// <summary>Rewriting line endings is not editing the script, and must not read as tampering.</summary>
    [Fact]
    public async Task ChangingOnlyLineEndingsIsNotSeenAsAnEdit()
    {
        Script("001_create.sql", "CREATE TABLE Cats (\n Name TEXT\n);");

        using var connection = Connect();
        Assert.True((await new MigrationHelper(_scripts, connection).Migrate()).Success);

        Script("001_create.sql", "CREATE TABLE Cats (\r\n Name TEXT\r\n);");

        Assert.True((await new MigrationHelper(_scripts, connection).Migrate()).Success);
    }

    [Fact]
    public async Task TheLedgerRecordsWhenEachScriptWasApplied()
    {
        Script("001_create.sql", "CREATE TABLE Cats (Name TEXT);");

        using var connection = Connect();
        await new MigrationHelper(_scripts, connection).Migrate();

        Assert.Equal(1, await Scalar(connection,
            "SELECT COUNT(*) FROM Migrations WHERE length(Checksum) > 0 AND length(AppliedAt) > 0;"));
    }

    /// <summary>
    /// A database migrated by an older Lilmihe has the one-column ledger. It must gain the columns
    /// without its history being re-applied — and its rows, whose checksum nobody recorded, must not
    /// be reported as tampered with.
    /// </summary>
    [Fact]
    public async Task ALedgerFromAnOlderVersionIsUpgradedWithoutReapplyingAnything()
    {
        using var connection = Connect();
        await connection.OpenAsync();

        using (var setup = connection.CreateCommand())
        {
            setup.CommandText = @"
                CREATE TABLE Migrations (Id Text PRIMARY KEY);
                INSERT INTO Migrations (Id) VALUES ('001_create.sql');
                CREATE TABLE Cats (Name TEXT);";
            await setup.ExecuteNonQueryAsync();
        }

        // Re-running this would fail: the table it creates already exists.
        Script("001_create.sql", "CREATE TABLE Cats (Name TEXT);");
        Script("002_insert.sql", "INSERT INTO Cats (Name) VALUES ('Mihe');");

        var result = await new MigrationHelper(_scripts, connection).Migrate();

        Assert.True(result.Success, result.Error?.Message ?? result.Message);
        Assert.Equal(["002_insert.sql"], result.SuccessFiles);
    }

    // ── Migrations handed over in memory ──────────────────────────────────────
    //
    // The same guarantees, from a source that never touches the filesystem: an application shipping
    // its migrations as embedded resources is the reason this exists.

    [Fact]
    public async Task AppliesScriptsGivenInMemory()
    {
        using var connection = Connect();
        var result = await new MigrationHelper([
            new MigrationScript("001_create.sql", "CREATE TABLE Cats (Name TEXT);"),
            new MigrationScript("002_insert.sql", "INSERT INTO Cats (Name) VALUES ('Mihe');"),
        ], connection).Migrate();

        Assert.True(result.Success, result.Error?.Message ?? result.Message);
        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM Cats;"));
    }

    /// <summary>
    /// Order comes from the name, not from the order the caller happened to build the list in.
    /// </summary>
    [Fact]
    public async Task ScriptsGivenInMemoryAreAppliedInNameOrder()
    {
        using var connection = Connect();
        var result = await new MigrationHelper([
            new MigrationScript("002_insert.sql", "INSERT INTO Cats (Name) VALUES ('Mihe');"),
            new MigrationScript("001_create.sql", "CREATE TABLE Cats (Name TEXT);"),
        ], connection).Migrate();

        Assert.True(result.Success, result.Error?.Message ?? result.Message);
        Assert.Equal(["001_create.sql", "002_insert.sql"], result.SuccessFiles);
    }

    /// <summary>
    /// The ledger does not care where a migration came from: one applied from disk must not be
    /// applied again when the same name arrives in memory, and vice versa.
    /// </summary>
    [Fact]
    public async Task AScriptAlreadyAppliedFromDiskIsNotReappliedFromMemory()
    {
        Script("001_create.sql", "CREATE TABLE Cats (Name TEXT);");

        using var connection = Connect();
        await new MigrationHelper(_scripts, connection).Migrate();

        // Re-running this would fail: the table it creates already exists.
        var result = await new MigrationHelper(
            [new MigrationScript("001_create.sql", "CREATE TABLE Cats (Name TEXT);")], connection).Migrate();

        Assert.True(result.Success, result.Error?.Message ?? result.Message);
        Assert.Empty(result.SuccessFiles);
    }

    [Fact]
    public async Task AnEditedScriptIsReportedWhenTheScriptsComeFromMemory()
    {
        using var connection = Connect();
        await new MigrationHelper(
            [new MigrationScript("001_create.sql", "CREATE TABLE Cats (Name TEXT);")], connection).Migrate();

        var result = await new MigrationHelper(
            [new MigrationScript("001_create.sql", "CREATE TABLE Dogs (Name TEXT);")], connection).Migrate();

        Assert.False(result.Success);
        Assert.Equal("001_create.sql", result.FailedFile);
    }

    // ── Where one statement ends and the next begins ──────────────────────────
    //
    // A semicolon only separates statements when it is not inside something. Cutting on every one
    // of them takes a valid script and hands the database fragments, which is the worst failure a
    // migrator has: the input was fine and the tool broke it.

    [Fact]
    public async Task ASemicolonInsideAStringLiteralDoesNotEndTheStatement()
    {
        Script("001_create.sql", "CREATE TABLE Cats (Name TEXT);");
        Script("002_insert.sql", "INSERT INTO Cats (Name) VALUES ('Mihe; the cat');");

        using var connection = Connect();
        var result = await new MigrationHelper(_scripts, connection).Migrate();

        Assert.True(result.Success, result.Error?.Message ?? result.Message);
        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM Cats WHERE Name = 'Mihe; the cat';"));
    }

    /// <summary>Doubling is SQL's own escape, and it must not read as the end of the literal.</summary>
    [Fact]
    public async Task AnEscapedQuoteInsideALiteralIsNotItsEnd()
    {
        Script("001_create.sql", "CREATE TABLE Cats (Name TEXT);");
        Script("002_insert.sql", "INSERT INTO Cats (Name) VALUES ('it''s; mine');");

        using var connection = Connect();
        var result = await new MigrationHelper(_scripts, connection).Migrate();

        Assert.True(result.Success, result.Error?.Message ?? result.Message);
        Assert.Equal(1, await Scalar(connection, "SELECT COUNT(*) FROM Cats WHERE Name = 'it''s; mine';"));
    }

    /// <summary>
    /// The one that actually happened: a comment explaining the migration in prose, with a
    /// semicolon in the middle of the sentence, cut in half and the tail sent to SQLite.
    /// </summary>
    [Fact]
    public async Task ASemicolonInsideALineCommentDoesNotEndTheStatement()
    {
        Script("001_create.sql", """
            -- Profiles of one game almost always agreed; where they did not, the oldest wins.
            CREATE TABLE Cats (Name TEXT); -- and a trailing one; here too
            """);

        using var connection = Connect();
        var result = await new MigrationHelper(_scripts, connection).Migrate();

        Assert.True(result.Success, result.Error?.Message ?? result.Message);
        Assert.Equal(0, await Scalar(connection, "SELECT COUNT(*) FROM Cats;"));
    }

    [Fact]
    public async Task ASemicolonInsideABlockCommentDoesNotEndTheStatement()
    {
        Script("001_create.sql", """
            /* one; two
               three; four */
            CREATE TABLE Cats (Name TEXT);
            """);

        using var connection = Connect();
        var result = await new MigrationHelper(_scripts, connection).Migrate();

        Assert.True(result.Success, result.Error?.Message ?? result.Message);
        Assert.Equal(0, await Scalar(connection, "SELECT COUNT(*) FROM Cats;"));
    }

    [Fact]
    public async Task ASemicolonInsideAQuotedIdentifierDoesNotEndTheStatement()
    {
        Script("001_create.sql", """CREATE TABLE "odd; name" (Name TEXT);""");

        using var connection = Connect();
        var result = await new MigrationHelper(_scripts, connection).Migrate();

        Assert.True(result.Success, result.Error?.Message ?? result.Message);
        Assert.Equal(0, await Scalar(connection, """SELECT COUNT(*) FROM "odd; name";"""));
    }

    /// <summary>A script whose last statement forgot the semicolon is still a statement.</summary>
    [Fact]
    public async Task TheLastStatementRunsWithoutATrailingSemicolon()
    {
        Script("001_create.sql", "CREATE TABLE Cats (Name TEXT)");

        using var connection = Connect();
        var result = await new MigrationHelper(_scripts, connection).Migrate();

        Assert.True(result.Success, result.Error?.Message ?? result.Message);
        Assert.Equal(0, await Scalar(connection, "SELECT COUNT(*) FROM Cats;"));
    }

    /// <summary>
    /// Splitting exists so a failure can name the statement that caused it. If the report pointed
    /// at the whole file, or at a fragment, there would be no reason to split at all.
    /// </summary>
    [Fact]
    public async Task AFailureNamesTheStatementThatFailed()
    {
        Script("001_create.sql", """
            CREATE TABLE Cats (Name TEXT);
            -- a comment with a semicolon; in it
            INSERT INTO Ghosts (Name) VALUES ('Nope');
            """);

        using var connection = Connect();
        var result = await new MigrationHelper(_scripts, connection).Migrate();

        Assert.False(result.Success);
        Assert.NotNull(result.FailedCommand);
        Assert.EndsWith("INSERT INTO Ghosts (Name) VALUES ('Nope')", result.FailedCommand);
    }

    [Fact]
    public async Task AnEmptyListOfScriptsIsNotAFailure()
    {
        using var connection = Connect();
        var result = await new MigrationHelper([], connection).Migrate();

        Assert.True(result.Success);
        Assert.Null(result.Error);
    }
}
