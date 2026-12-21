using CCReimagined.Core.Model;

namespace CCReimagined.Core.Scripting;

/// <summary>
/// One statement of a script, without its terminator. A PL/SQL block (Oracle's drop-if-exists)
/// is marked, because a script ends it with a "/" line rather than a semicolon.
/// </summary>
public sealed record SqlStatement(string Sql, bool IsBlock = false);

/// <summary>
/// What a provider reads from its catalog to re-create a table: the statements that build it,
/// and the ones the row inserts need around them so the keys survive (SQL Server's
/// IDENTITY_INSERT, PostgreSQL's sequence reset, Oracle's identity switch).
/// </summary>
public sealed record TableDefinition
{
    /// <summary>CREATE TABLE and everything after it: indexes, comments, triggers, owned sequences.</summary>
    public required IReadOnlyList<SqlStatement> Create { get; init; }

    /// <summary>Run before the row inserts.</summary>
    public IReadOnlyList<SqlStatement> BeforeRows { get; init; } = [];

    /// <summary>Run after the row inserts, typically to move an identity past the highest key.</summary>
    public IReadOnlyList<SqlStatement> AfterRows { get; init; } = [];

    /// <summary>Written between the column list and VALUES, e.g. PostgreSQL's OVERRIDING SYSTEM VALUE.</summary>
    public string? InsertModifier { get; init; }

    /// <summary>Columns the database fills itself and won't take a value for, beyond the computed ones.</summary>
    public IReadOnlyCollection<string> ColumnsNotInserted { get; init; } = [];

    /// <summary>What the script leaves out or can't reproduce, written at the top as comments.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>What to put in a drop and re-create script.</summary>
public sealed record TableScriptOptions
{
    /// <summary>Adds an INSERT for every row the table holds, so the data survives the re-create.</summary>
    public bool IncludeRows { get; init; }

    /// <summary>The most rows to script; 0 scripts them all.</summary>
    public int MaxRows { get; init; }

    /// <summary>Where the table came from, for the header ("PostgreSQL — host/database").</summary>
    public string? SourceDescription { get; init; }

    /// <summary>Stamped into the header; tests fix it so the output is stable.</summary>
    public DateTimeOffset? GeneratedAt { get; init; }
}

/// <summary>A finished drop and re-create script.</summary>
public sealed record TableScript
{
    public required TableRef Table { get; init; }

    /// <summary>The script as a file would hold it: comments, terminators and batch separators.</summary>
    public required string Text { get; init; }

    /// <summary>The same statements without comments or terminators, in order, ready to execute one by one.</summary>
    public required IReadOnlyList<SqlStatement> Statements { get; init; }

    /// <summary>Rows in the table when it was read; null when rows weren't asked for.</summary>
    public long? RowCount { get; init; }

    /// <summary>Rows written as INSERT statements.</summary>
    public int RowsScripted { get; init; }

    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>True when <see cref="TableScriptOptions.MaxRows"/> stopped the inserts short of the whole table.</summary>
    public bool IsTruncated => RowCount is { } count && RowsScripted < count;
}

/// <summary>Notes collected while scripting, each kept once however many rows raise it.</summary>
public sealed class ScriptNotes
{
    private readonly List<string> _notes = [];
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    public void Add(string note)
    {
        if (_seen.Add(note))
            _notes.Add(note);
    }

    public IReadOnlyList<string> ToList() => _notes.ToList();
}
