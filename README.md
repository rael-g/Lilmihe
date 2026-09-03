# Little Migration Helper
## Overview
Lilmihe is a versatile database migration tool designed to simplify the process of applying SQL scripts to a database. Whether integrated as a library into your .NET Core project or used as a standalone command-line application, Lilmihe provides a seamless solution for managing database migrations.

## Features
* Automated Script Execution: Automatically detects and executes SQL scripts located in a specified directory.
* Transaction Management: Executes each script within a transaction to ensure atomicity. If an error occurs, changes are rolled back to maintain database integrity.
* Migration Tracking: Keeps track of applied migrations using a dedicated table in the database to avoid reapplying the same script.
* Change Detection: Records a checksum of every script it applies, and refuses to continue if one of them is edited afterwards.
* Error Handling: Captures and reports errors encountered during the migration process, including specific commands and files that failed.
* No Dependencies: The library is built on ADO.NET alone.

### Writing the scripts

A script may hold as many statements as you like, separated by `;`. Lilmihe scans for the separators
rather than splitting on the character, so a semicolon inside a string literal, a quoted identifier,
a `--` comment or a `/* */` comment is left where it is.

The one thing it cannot express is a **trigger**: `CREATE TRIGGER ... BEGIN ... ; ... END` puts
semicolons in the body that are neither quoted nor separators, and telling those apart takes a real
SQL parser. Create triggers from application code instead.

The library talks plain ADO.NET and aims to work against any engine, but **SQLite is the only one it has been tested against** — and it is the one the command-line tool ships with. Two spots are dialect-sensitive if you try another: `CREATE TABLE IF NOT EXISTS` and `ALTER TABLE ... ADD COLUMN`, both used only for the migrations table itself, and both overridable by subclassing `MigrationHelper`.

## Importing
To use Lilmihe as a library in your .NET project, install the NuGet package:

```bash
dotnet add package Lilmihe.Lib
```

## Building the Tool from the Source Code
### Requirements
* .NET SDK (version 8.0 or later)
* Git
### Steps

* Clone the Repository:
```bash
git clone https://github.com/Rael-G/Lilmihe.git
cd Lilmihe
```

* Publish the Executable:
```bash
dotnet publish Lilmihe.Tool/Lilmihe.Tool.csproj
```
The compiled executable will be located in the artifacts/publish/Lilmihe.Tool/release/ directory. You can then use this executable to run the Tool application.

## Usage
### As a Library
Integrate Lilmihe into your .NET Core project to automate database migrations:
```C#
using Lilmihe;
using Microsoft.Data.Sqlite;

var scriptsPath = "path_to_your_scripts";
using var connection = new SqliteConnection("Data Source=database.db");
var migrator = new MigrationHelper(scriptsPath, connection);
var result = await migrator.Migrate();

if (result.Success)
{
    Console.WriteLine("Migration completed successfully.");
    
}
else
{
    Console.WriteLine($"Migration failed: {result.Message}");
    if (result.Error != null)
    {
        Console.WriteLine($"File: {result.Error.Message}");
    }
}
```

Migrations do not have to be files. An application that ships them inside its own assembly can hand
them over directly, which is usually what you want — a migration on disk is a migration the user can
edit or delete:

```C#
var scripts = new[]
{
    new MigrationScript("001_initial.sql", ReadEmbeddedResource("001_initial.sql")),
    new MigrationScript("002_add_col.sql", ReadEmbeddedResource("002_add_col.sql")),
};

var result = await new MigrationHelper(scripts, connection).Migrate();
```

The `Name` is what goes in the ledger and what decides the order, exactly as the file name does — so
the same zero-padding rule applies, and switching a project between the two sources changes nothing
as long as the names stay the same.

### As a Command-Line Application
Use Lilmihe from the command line to execute database migrations:

```bash
lilmihe --sqlite -c "Your_Connection_String" -p "path_to_your_sql_scripts"
```

## Migration Scripts
Place your SQL migration scripts in the specified directory, or hand them over as `MigrationScript`
values. Either way they are applied in ordinal order of their names, so **pad the numbers**: without
padding, `Migration_10` runs before `Migration_2`.

An applied script is history. Editing one is reported as an error rather than ignored — add a new script instead.

## The Migrations Table
Lilmihe creates and maintains one table:

| Column | Meaning |
| --- | --- |
| `Id` | The script's file name |
| `Checksum` | SHA-256 of its content, with line endings normalised |
| `AppliedAt` | UTC timestamp, round-trip format |

Databases migrated by version 1.0 have the `Id` column only; the missing columns are added on the next run, and their existing rows keep an empty checksum, which means "applied before checksums were recorded" and is not treated as an edit.

## Upgrading from 1.0
`MigrationHelper` now takes a `DbConnection` instead of an `IDbConnection`. Asynchronous execution is only available on the former, and it is what replacing Dapper with ADO.NET requires. `SqliteConnection`, `NpgsqlConnection` and `SqlConnection` all derive from it, so most callers only change the declared type — or nothing at all.

Two behaviours also changed:

* The connection is no longer disposed by `Migrate()`. Whoever opened it closes it, and the helper can now be used more than once.
* A scripts directory with no `.sql` files is a success, not a failure. The tool exits 0 and says everything is up to date.
