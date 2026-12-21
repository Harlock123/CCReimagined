using System.Data.Common;
using System.Text;
using CCReimagined.Core.Model;
using CCReimagined.Core.Providers;

namespace CCReimagined.Core.Scripting;

/// <summary>
/// Writes a script that drops a table and builds it again, optionally followed by one INSERT
/// per row so the data comes back too. The engine-specific parts come from the provider: its
/// <see cref="IDatabaseProvider.ScriptDialect"/> (literals, DROP, terminators) and its
/// <see cref="IDatabaseProvider.ScriptTableDefinitionAsync"/> (the CREATE statements).
/// </summary>
public static class TableScripter
{
    /// <summary>How often <c>progress</c> hears about rows, so a big table doesn't flood the UI.</summary>
    private const int ProgressEvery = 500;

    public static async Task<TableScript> ScriptAsync(
        IDatabaseProvider provider,
        string connectionString,
        TableSchema schema,
        TableScriptOptions options,
        IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        if (schema.Table.Kind != RelationKind.Table)
            throw new InvalidOperationException($"{schema.Table.QualifiedName} is a view; only tables can be dropped and re-created.");

        var dialect = provider.ScriptDialect;
        var notes = new ScriptNotes();

        await using var cn = await provider.OpenConnectionAsync(connectionString, ct);

        var definition = await provider.ScriptTableDefinitionAsync(cn, schema, ct);
        foreach (var note in definition.Notes)
            notes.Add(note);

        var drop = dialect.DropTable(schema.Table);
        var rows = new List<SqlStatement>();
        long? rowCount = null;
        var scripted = 0;

        if (options.IncludeRows)
        {
            rowCount = await CountAsync(cn, dialect.Qualify(schema.Table), ct);
            scripted = await ScriptRowsAsync(provider, cn, schema, definition, options, rows, notes, progress, ct);
        }

        var dataStatements = rows.Count == 0
            ? []
            : definition.BeforeRows.Concat(rows).Concat(definition.AfterRows).ToList();

        var script = new TableScript
        {
            Table = schema.Table,
            Statements = [drop, .. definition.Create, .. dataStatements],
            RowCount = rowCount,
            RowsScripted = scripted,
            Notes = notes.ToList(),
            Text = "",
        };

        return script with
        {
            Text = Render(dialect, schema.Table, options, script, drop, definition.Create, dataStatements),
        };
    }

    private static async Task<long> CountAsync(DbConnection cn, string qualified, CancellationToken ct)
    {
        await using var cmd = cn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM {qualified}";
        cmd.CommandTimeout = 0;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
    }

    private static async Task<int> ScriptRowsAsync(
        IDatabaseProvider provider,
        DbConnection cn,
        TableSchema schema,
        TableDefinition definition,
        TableScriptOptions options,
        List<SqlStatement> rows,
        ScriptNotes notes,
        IProgress<int>? progress,
        CancellationToken ct)
    {
        var dialect = provider.ScriptDialect;
        var profile = provider.CodegenProfile;
        var skipped = new HashSet<string>(definition.ColumnsNotInserted, StringComparer.Ordinal);

        var columns = schema.Columns
            .Where(c => dialect.CanInsert(c) && !skipped.Contains(c.Name))
            .OrderBy(c => c.Ordinal)
            .ToList();

        foreach (var left in schema.Columns.Except(columns))
            notes.Add($"{left.Name} isn't in the INSERT statements: the database fills it in.");

        if (columns.Count == 0)
            return 0;

        var qualified = dialect.Qualify(schema.Table);
        var keys = schema.Columns.Where(c => c.IsPrimaryKey).OrderBy(c => c.Ordinal).ToList();
        var limit = options.MaxRows > 0 ? options.MaxRows : 0;

        var select = new StringBuilder("SELECT ");
        if (limit > 0 && profile.LimitIsPrefix)
            select.Append(profile.LimitClause(limit)).Append(' ');
        select.Append(string.Join(", ", columns.Select(dialect.SelectExpression)));
        select.Append(" FROM ").Append(qualified);
        if (keys.Count > 0)
            select.Append(" ORDER BY ").Append(string.Join(", ", keys.Select(k => dialect.Quote(k.Name))));
        if (limit > 0 && !profile.LimitIsPrefix)
            select.Append(' ').Append(profile.LimitClause(limit));

        var prefix = $"INSERT INTO {qualified} ({string.Join(", ", columns.Select(c => dialect.Quote(c.Name)))})" +
                     (definition.InsertModifier is { } modifier ? " " + modifier : "") +
                     " VALUES (";

        await using var cmd = cn.CreateCommand();
        cmd.CommandText = select.ToString();
        cmd.CommandTimeout = 0;
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        var line = new StringBuilder();
        var count = 0;

        while (await reader.ReadAsync(ct))
        {
            line.Clear().Append(prefix);

            for (var i = 0; i < columns.Count; i++)
            {
                if (i > 0)
                    line.Append(", ");

                line.Append(dialect.Literal(Read(reader, i, columns[i], notes), columns[i], notes));
            }

            rows.Add(new SqlStatement(line.Append(')').ToString()));
            count++;

            if (count % ProgressEvery == 0)
                progress?.Report(count);

            if (limit > 0 && count >= limit)
                break;
        }

        progress?.Report(count);
        return count;
    }

    /// <summary>
    /// One value, or null with a note when the client can't read it (SQL Server's hierarchyid
    /// and spatial types need an assembly this tool doesn't ship).
    /// </summary>
    private static object? Read(DbDataReader reader, int ordinal, ColumnInfo column, ScriptNotes notes)
    {
        try
        {
            return reader.IsDBNull(ordinal) ? null : reader.GetValue(ordinal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            notes.Add($"{column.Name} ({column.NativeTypeName}) couldn't be read and was written as NULL: {ex.Message}");
            return null;
        }
    }

    private static string Render(
        SqlScriptDialect dialect,
        TableRef table,
        TableScriptOptions options,
        TableScript script,
        SqlStatement drop,
        IReadOnlyList<SqlStatement> create,
        IReadOnlyList<SqlStatement> data)
    {
        var text = new StringBuilder();
        var when = options.GeneratedAt ?? DateTimeOffset.Now;

        var header = new List<string>
        {
            $"Drop and re-create {table.QualifiedName}",
        };
        if (!string.IsNullOrWhiteSpace(options.SourceDescription))
            header.Add($"From {options.SourceDescription}");
        header.Add($"Written by CCReimagined on {when:yyyy-MM-dd HH:mm}");
        header.Add("");
        header.Add("Running this deletes the table and everything in it" +
                   (options.IncludeRows ? ", then puts the rows below back." : ". Rows aren't included."));
        header.Add("A table that another table's foreign key points to can't be dropped until that key is.");
        header.Add("Permissions granted on the table aren't included.");

        if (script.IsTruncated)
            header.Add($"Only the first {script.RowsScripted:N0} of {script.RowCount:N0} rows are included.");

        if (script.Notes.Count > 0)
        {
            header.Add("");
            header.AddRange(script.Notes.Select(n => "Note: " + n));
        }

        text.Append(SqlScriptDialect.Comment(string.Join("\n", header))).Append("\n\n");

        foreach (var line in dialect.Prologue)
            text.Append(line).Append('\n');
        if (dialect.Prologue.Count > 0)
            text.Append('\n');

        Section(text, dialect, "Drop", [drop], spaced: true);
        Section(text, dialect, "Re-create", create, spaced: true);

        if (options.IncludeRows)
        {
            var title = script.RowsScripted == 1 ? "1 row" : $"{script.RowsScripted:N0} rows";
            Section(text, dialect, title, data, spaced: false);
        }

        return text.ToString().TrimEnd() + "\n";
    }

    /// <param name="spaced">Definitions read better a blank line apart; INSERTs go one per line.</param>
    private static void Section(
        StringBuilder text, SqlScriptDialect dialect, string title, IReadOnlyList<SqlStatement> statements, bool spaced)
    {
        text.Append(SqlScriptDialect.Comment(title)).Append('\n');
        text.Append(string.Join(spaced ? "\n\n" : "\n", statements.Select(dialect.Terminate))).Append('\n');

        if (dialect.BatchSeparator is { } go)
            text.Append(go).Append('\n');

        text.Append('\n');
    }
}
