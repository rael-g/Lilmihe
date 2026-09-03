using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace Lilmihe
{
    public class MigrationHelper
    {
        protected readonly DbConnection Connection;

        /// <summary>Set by the directory constructor; null when the scripts were handed over directly.</summary>
        private readonly string? ScriptsPath;

        /// <summary>Set by the in-memory constructor; null when the scripts come from a directory.</summary>
        private readonly MigrationScript[]? Scripts;

        /// <summary>Reads the migrations from the <c>.sql</c> files in a directory.</summary>
        public MigrationHelper(string scriptsPath, DbConnection connection)
        {
            ScriptsPath = scriptsPath ?? throw new ArgumentNullException(nameof(scriptsPath));
            Connection = connection;
        }

        /// <summary>
        /// Takes the migrations already in memory — embedded resources, most often.
        ///
        /// Reading a directory is one source of migrations, not the definition of one. An
        /// application that ships its migrations inside its own assembly had to write them back out
        /// to a temporary folder just to have a path to hand over, which is a lot of filesystem for
        /// something that was already a string.
        /// </summary>
        public MigrationHelper(IEnumerable<MigrationScript> scripts, DbConnection connection)
        {
            Scripts = scripts?.ToArray() ?? throw new ArgumentNullException(nameof(scripts));
            Connection = connection;
        }

        public async Task<MigrationResult> Migrate()
        {
            // A fresh result per call: kept as a field, a second Migrate() reported the first
            // one's files as if they had just been applied.
            var result = new MigrationResult();

            MigrationScript[] scripts;
            try
            {
                scripts = ReadScripts();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException)
            {
                result.Error = e;
                // No FailedFile: nothing was applied, so there is no failing migration to name. The
                // exception carries the offending path when a single file is what went wrong.
                result.Message = $"Could not read the scripts on path '{ScriptsPath}'";
                return result;
            }

            if (scripts.Length == 0)
            {
                // Nothing to do is not a failure — the tool exits 0 and says so.
                result.Success = true;
                result.Message = ScriptsPath != null
                    ? $"There are no SQL files on path '{ScriptsPath}'"
                    : "There are no migrations to apply";
                return result;
            }

            // Whoever opened the connection closes it. Migrate() used to dispose a connection it
            // was handed, which broke the caller's expectations and made the helper single-use.
            var openedHere = false;
            if (Connection.State != ConnectionState.Open)
            {
                try
                {
                    await Connection.OpenAsync();
                    openedHere = true;
                }
                catch (DbException e)
                {
                    result.Error = e;
                    result.Message = "Error when trying to establish connection";
                    return result;
                }
            }

            try
            {
                await CreateMigrationsTable();
                await ExecuteScripts(scripts, result);

                result.Success = true;
                if (result.SuccessFiles.Count == 0)
                    result.Message = "Everything is up to date";
            }
            catch (DbException)
            {
                // The failing step already recorded the file, the command and the exception.
            }
            catch (Exception e)
            {
                // A migration can fail for reasons that are not the database's — a checksum that no
                // longer matches, say. Either this method reports through the result or it throws;
                // it used to do half of each.
                result.Error ??= e;
            }
            finally
            {
                if (openedHere)
                    Connection.Close();
            }

            return result;
        }

        /// <summary>
        /// The migrations to apply, in the order they will be applied.
        ///
        /// When they come from a directory, every file is read here, before any of them is applied.
        /// A file that cannot be read then fails the run outright, rather than halfway through with
        /// some migrations already committed and no way to tell which.
        /// </summary>
        private MigrationScript[] ReadScripts()
        {
            if (Scripts != null)
                return Scripts.OrderBy(s => s.Name, StringComparer.Ordinal).ToArray();

            // By file name, not by full path: a path component could otherwise decide the order.
            return Directory.GetFiles(ScriptsPath!, "*.sql")
                .OrderBy(Path.GetFileName, StringComparer.Ordinal)
                .Select(f => new MigrationScript(Path.GetFileName(f), File.ReadAllText(f)))
                .ToArray();
        }

        private async Task ExecuteScripts(MigrationScript[] scripts, MigrationResult result)
        {
            foreach (var script in scripts)
            {
                var checksum = Checksum(script.Content);
                var applied = await GetAppliedChecksum(script.Name);

                if (applied != null)
                {
                    VerifyChecksum(script.Name, applied, checksum, result);
                    continue;
                }

                var commands = SplitCommands(script.Content);

                using var transaction = Connection.BeginTransaction();
                try
                {
                    await ExecuteCommands(commands, transaction, result);
                    await InsertMigration(script.Name, checksum, transaction);
                }
                catch (DbException)
                {
                    transaction.Rollback();
                    result.FailedFile = script.Name;
                    throw;
                }

                transaction.Commit();

                // Only after the commit: a migration listed as applied that then failed to commit is
                // the one lie a migration report must never tell.
                result.SuccessFiles.Add(script.Name);
            }
        }

        private async Task ExecuteCommands(string[] commands, DbTransaction transaction, MigrationResult result)
        {
            foreach (var command in commands)
            {
                try
                {
                    await Execute(command, transaction);
                }
                catch (DbException e)
                {
                    result.FailedCommand = command.Trim();
                    result.Error = e;
                    throw;
                }
            }
        }

        /// <summary>
        /// The statements of a script, cut on the semicolons that actually separate statements.
        ///
        /// This was <c>sql.Split(';')</c> once, which is splitting text rather than splitting SQL.
        /// A separator is only a separator outside a string literal, a quoted identifier and a
        /// comment — and a script containing any of those is perfectly valid SQL that the naive
        /// version turned into invalid fragments, reporting an error that pointed at half a
        /// sentence.
        ///
        /// This is a scanner, not a parser: it knows where a semicolon cannot be a separator, and
        /// nothing else about the language. The one construct that defeats it is a semicolon that
        /// is neither quoted nor a separator — the body of a CREATE TRIGGER, between BEGIN and END.
        /// Telling those apart needs the grammar, so triggers are out of scope and documented as
        /// such rather than half-supported.
        /// </summary>
        private static string[] SplitCommands(string sql)
        {
            var commands = new List<string>();
            var start = 0;

            for (var i = 0; i < sql.Length; i++)
            {
                var c = sql[i];

                // A doubled quote is SQL's own escape, and it needs no special case: the closing
                // quote ends the literal and the one right after it opens a new one, which lands
                // the scanner back inside exactly where it belongs.
                if (c == '\'' || c == '"' || c == '`')
                {
                    i = IndexAfter(sql, i + 1, c);
                }
                else if (c == '[')
                {
                    i = IndexAfter(sql, i + 1, ']');
                }
                else if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
                {
                    // To the end of the line, and the newline itself may stay in the statement.
                    var end = sql.IndexOf('\n', i);
                    i = end < 0 ? sql.Length : end;
                }
                else if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
                {
                    var end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    i = end < 0 ? sql.Length : end + 1;
                }
                else if (c == ';')
                {
                    commands.Add(sql.Substring(start, i - start));
                    start = i + 1;
                }
            }

            // Whatever trails the last separator. A script whose final statement has no semicolon
            // is still a statement, and the whitespace filter drops the usual trailing newline.
            commands.Add(sql.Substring(start));

            return commands.Where(c => !string.IsNullOrWhiteSpace(c)).ToArray();
        }

        /// <summary>
        /// The index of the next <paramref name="closer"/> at or after <paramref name="from"/>, or
        /// the end of the text when it never comes. Unterminated is left to the database to
        /// complain about: the scanner's job is to not cut in the middle of it.
        /// </summary>
        private static int IndexAfter(string sql, int from, char closer)
        {
            var index = sql.IndexOf(closer, from);
            return index < 0 ? sql.Length : index;
        }

        /// <summary>
        /// A script that changed after being applied is silently ignored without this check: the
        /// edit looks like it went in, and only the next fresh database disagrees. Line endings are
        /// normalised first so a checkout that rewrote them is not mistaken for an edit.
        /// </summary>
        private void VerifyChecksum(string fileName, string applied, string current, MigrationResult result)
        {
            // Empty means the row predates checksums, so there is nothing to compare against.
            if (applied.Length == 0 || applied == current)
                return;

            result.FailedFile = fileName;
            result.Message =
                $"'{fileName}' was already applied, but its content has changed since. " +
                "Applied migrations are history: add a new script instead of editing this one.";

            var error = new InvalidOperationException(result.Message);
            result.Error = error;
            throw error;
        }

        private static string Checksum(string content)
        {
            var normalized = content.Replace("\r\n", "\n");

            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(normalized));

#if NETSTANDARD2_1
            return string.Concat(hash.Select(b => b.ToString("x2")));
#else
            return Convert.ToHexString(hash).ToLowerInvariant();
#endif
        }

        /// <summary>
        /// One statement, optionally parameterised. This is all the lib ever asked of Dapper, and
        /// doing it by hand is what leaves the package with no dependencies at all.
        /// </summary>
        protected async Task<int> Execute(string sql, DbTransaction? transaction, params (string Name, object Value)[] parameters)
        {
            using var command = Connection.CreateCommand();
            command.CommandText = sql;
            command.Transaction = transaction;

            foreach (var (name, value) in parameters)
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = value;
                command.Parameters.Add(parameter);
            }

            return await command.ExecuteNonQueryAsync();
        }

        protected virtual async Task CreateMigrationsTable()
        {
            var sql = @"
            CREATE TABLE IF NOT EXISTS Migrations (
                Id Text PRIMARY KEY,
                Checksum Text NOT NULL DEFAULT '',
                AppliedAt Text NOT NULL DEFAULT ''
            );
        ";
            await Execute(sql, null);

            // A database migrated by an older Lilmihe has the one-column table, and CREATE TABLE IF
            // NOT EXISTS leaves it alone. Probing beats a dialect-specific catalog query; the
            // existing rows keep an empty checksum, which reads as "applied before we recorded it".
            await AddColumnIfMissing("Checksum");
            await AddColumnIfMissing("AppliedAt");
        }

        private async Task AddColumnIfMissing(string column)
        {
            try
            {
                using var probe = Connection.CreateCommand();
                probe.CommandText = $"SELECT {column} FROM Migrations WHERE 1 = 0;";
                await probe.ExecuteNonQueryAsync();
                return;
            }
            catch (DbException)
            {
                // Absent — fall through and add it.
            }

            await Execute($"ALTER TABLE Migrations ADD COLUMN {column} Text NOT NULL DEFAULT '';", null);
        }

        protected virtual async Task InsertMigration(string id, string checksum, DbTransaction? transaction)
        {
            var sql = @"
            INSERT INTO Migrations (Id, Checksum, AppliedAt)
            VALUES(
                @Id, @Checksum, @AppliedAt
            );
        ";
            await Execute(sql, transaction,
                ("@Id", id),
                ("@Checksum", checksum),
                ("@AppliedAt", DateTime.UtcNow.ToString("o")));
        }

        /// <summary>
        /// The checksum recorded for a script, or null if it was never applied. Null and empty mean
        /// different things here: never applied, versus applied before checksums were recorded.
        /// </summary>
        protected virtual async Task<string?> GetAppliedChecksum(string id)
        {
            var sql = @"
            SELECT Checksum
            FROM Migrations
            WHERE Id = @Id;
        ";

            using var command = Connection.CreateCommand();
            command.CommandText = sql;

            var parameter = command.CreateParameter();
            parameter.ParameterName = "@Id";
            parameter.Value = id;
            command.Parameters.Add(parameter);

            var checksum = await command.ExecuteScalarAsync();
            return checksum == null || checksum == DBNull.Value ? null : Convert.ToString(checksum) ?? string.Empty;
        }
    }
}
