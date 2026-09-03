using System;

namespace Lilmihe
{
    /// <summary>
    /// One migration: a name, and the SQL under it.
    ///
    /// The name is what goes in the ledger, so it identifies the migration forever. It is the file
    /// name when the scripts come from a directory, and whatever the caller chooses when they come
    /// from anywhere else. Either way it decides the order, ordinally — so pad the numbers, because
    /// "010" sorting before "002" is not what anyone means by it.
    /// </summary>
    public readonly struct MigrationScript
    {
        public string Name { get; }

        public string Content { get; }

        public MigrationScript(string name, string content)
        {
            Name    = name    ?? throw new ArgumentNullException(nameof(name));
            Content = content ?? throw new ArgumentNullException(nameof(content));
        }
    }
}
