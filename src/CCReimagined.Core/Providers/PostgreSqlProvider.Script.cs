using System.Data.Common;
using System.Text;
using CCReimagined.Core.Model;
using CCReimagined.Core.Scripting;
using Npgsql;

namespace CCReimagined.Core.Providers;

public sealed partial class PostgreSqlProvider
{
    public SqlScriptDialect ScriptDialect => _scriptDialect ??= new PostgreSqlScriptDialect(CodegenProfile);
    private SqlScriptDialect? _scriptDialect;

    public async Task<DbConnection> OpenConnectionAsync(string cs, CancellationToken ct = default)
    {
        var cn = new NpgsqlConnection(cs);
        await cn.OpenAsync(ct);
        return cn;
    }

    private sealed record PgColumn(
        string Name, string Type, bool NotNull, string? Default, char Identity, char Generated, string? Collation, string? Comment);

    private sealed record PgSequence(
        string Column, char Kind, string Name, string Type, long Start, long Increment, long Min, long Max, long Cache, bool Cycle);

    /// <summary>
    /// PostgreSQL has no SHOW CREATE TABLE (pg_dump does it outside the server), so this builds
    /// one from pg_catalog, using the server's own functions for every piece it can describe
    /// (format_type, pg_get_expr, pg_get_constraintdef, pg_get_indexdef, pg_get_triggerdef).
    /// A serial column's sequence belongs to the table and goes with the DROP, so it's created
    /// again first and handed back to the column afterwards.
    /// </summary>
    public async Task<TableDefinition> ScriptTableDefinitionAsync(
        DbConnection cn, TableSchema schema, CancellationToken ct = default)
    {
        var table = CodegenProfile.QualifyRelation(schema.Table);
        var rel = ("@rel", (object?)table);
        var quote = CodegenProfile.QuoteIdentifier;
        var notes = new List<string>();

        // ---- the table itself
        string persistence, relkind;
        bool isPartition;
        string? tableComment;

        const string tableSql = """
            SELECT c.relpersistence::text, c.relkind::text, c.relispartition, obj_description(c.oid, 'pg_class')
            FROM pg_class c
            WHERE c.oid = @rel::regclass
            """;

        await using (var cmd = AdoHelpers.Command(cn, tableSql, rel))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct))
                throw new InvalidOperationException($"PostgreSQL has no table {schema.Table.QualifiedName}.");

            persistence = r.GetString(0);
            relkind = r.GetString(1);
            isPartition = r.GetBoolean(2);
            tableComment = r.IsDBNull(3) ? null : r.GetString(3);
        }

        if (relkind == "p")
            notes.Add("This is a partitioned table: its partitioning and its partitions aren't included.");
        if (isPartition)
            notes.Add("This table is a partition of another; it's re-created as a table of its own.");

        // ---- columns
        const string columnSql = """
            SELECT a.attname,
                   format_type(a.atttypid, a.atttypmod),
                   a.attnotnull,
                   pg_get_expr(d.adbin, d.adrelid),
                   a.attidentity::text,
                   a.attgenerated::text,
                   CASE WHEN a.attcollation <> 0 AND a.attcollation <> t.typcollation
                        THEN quote_ident(cns.nspname) || '.' || quote_ident(co.collname) END,
                   col_description(a.attrelid, a.attnum)
            FROM pg_attribute a
            JOIN pg_type t ON t.oid = a.atttypid
            LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
            LEFT JOIN pg_collation co ON co.oid = a.attcollation
            LEFT JOIN pg_namespace cns ON cns.oid = co.collnamespace
            WHERE a.attrelid = @rel::regclass AND a.attnum > 0 AND NOT a.attisdropped
            ORDER BY a.attnum
            """;

        var columns = new List<PgColumn>();
        await using (var cmd = AdoHelpers.Command(cn, columnSql, rel))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                columns.Add(new PgColumn(
                    r.GetString(0),
                    r.GetString(1),
                    r.GetBoolean(2),
                    r.IsDBNull(3) ? null : r.GetString(3),
                    FirstChar(r, 4),
                    FirstChar(r, 5),
                    r.IsDBNull(6) ? null : r.GetString(6),
                    r.IsDBNull(7) ? null : r.GetString(7)));
            }
        }

        // ---- sequences the table owns: serial ('a') and identity ('i')
        const string sequenceSql = """
            SELECT a.attname, d.deptype::text,
                   quote_ident(sn.nspname) || '.' || quote_ident(s.relname),
                   format_type(sq.seqtypid, NULL),
                   sq.seqstart, sq.seqincrement, sq.seqmin, sq.seqmax, sq.seqcache, sq.seqcycle
            FROM pg_depend d
            JOIN pg_class s ON s.oid = d.objid AND s.relkind = 'S'
            JOIN pg_namespace sn ON sn.oid = s.relnamespace
            JOIN pg_sequence sq ON sq.seqrelid = s.oid
            JOIN pg_attribute a ON a.attrelid = d.refobjid AND a.attnum = d.refobjsubid
            WHERE d.classid = 'pg_class'::regclass
              AND d.refclassid = 'pg_class'::regclass
              AND d.refobjid = @rel::regclass
              AND d.deptype IN ('a', 'i')
            ORDER BY a.attnum
            """;

        var sequences = new List<PgSequence>();
        await using (var cmd = AdoHelpers.Command(cn, sequenceSql, rel))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                sequences.Add(new PgSequence(
                    r.GetString(0), FirstChar(r, 1), r.GetString(2), r.GetString(3),
                    r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7), r.GetInt64(8), r.GetBoolean(9)));
            }
        }

        // ---- constraints, written into the CREATE TABLE (contype 'n' is PostgreSQL 18's NOT NULL, already on the column)
        const string constraintSql = """
            SELECT conname, pg_get_constraintdef(oid, true)
            FROM pg_constraint
            WHERE conrelid = @rel::regclass AND contype IN ('p', 'u', 'x', 'c', 'f')
            ORDER BY CASE contype WHEN 'p' THEN 0 WHEN 'u' THEN 1 WHEN 'x' THEN 2 WHEN 'c' THEN 3 ELSE 4 END, conname
            """;

        var constraints = new List<string>();
        await using (var cmd = AdoHelpers.Command(cn, constraintSql, rel))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
                constraints.Add($"CONSTRAINT {quote(r.GetString(0))} {r.GetString(1)}");
        }

        // ---- indexes that no constraint made, and triggers
        const string indexSql = """
            SELECT pg_get_indexdef(i.indexrelid)
            FROM pg_index i
            JOIN pg_class ic ON ic.oid = i.indexrelid
            WHERE i.indrelid = @rel::regclass
              AND NOT EXISTS (
                  SELECT 1 FROM pg_constraint c
                  WHERE c.conindid = i.indexrelid AND c.conrelid = i.indrelid AND c.contype IN ('p', 'u', 'x'))
            ORDER BY ic.relname
            """;

        var indexes = await AdoHelpers.ReadStringsAsync(cn, indexSql, ct, rel);

        const string triggerSql = """
            SELECT pg_get_triggerdef(t.oid, true)
            FROM pg_trigger t
            WHERE t.tgrelid = @rel::regclass AND NOT t.tgisinternal
            ORDER BY t.tgname
            """;

        var triggers = await AdoHelpers.ReadStringsAsync(cn, triggerSql, ct, rel);

        // ---- write it
        var create = new List<SqlStatement>();
        var owned = sequences.Where(s => s.Kind == 'a').ToList();

        foreach (var seq in owned)
        {
            create.Add(new SqlStatement(
                $"CREATE SEQUENCE IF NOT EXISTS {seq.Name} AS {seq.Type} INCREMENT BY {seq.Increment} " +
                $"MINVALUE {seq.Min} MAXVALUE {seq.Max} START WITH {seq.Start} CACHE {seq.Cache} " +
                (seq.Cycle ? "CYCLE" : "NO CYCLE")));
        }

        var lines = new List<string>();
        foreach (var column in columns)
        {
            var line = new StringBuilder($"    {quote(column.Name)} {column.Type}");

            if (column.Collation is not null)
                line.Append(" COLLATE ").Append(column.Collation);

            if (column.Identity is 'a' or 'd')
            {
                line.Append(column.Identity == 'a' ? " GENERATED ALWAYS AS IDENTITY" : " GENERATED BY DEFAULT AS IDENTITY");

                if (sequences.FirstOrDefault(s => s.Kind == 'i' && s.Column == column.Name) is { } seq &&
                    (seq.Start != 1 || seq.Increment != 1))
                {
                    line.Append($" (START WITH {seq.Start} INCREMENT BY {seq.Increment})");
                }
            }
            else if (column.Generated is 's' or 'v' && column.Default is not null)
            {
                line.Append($" GENERATED ALWAYS AS ({column.Default}) {(column.Generated == 's' ? "STORED" : "VIRTUAL")}");
            }
            else if (column.Default is not null)
            {
                line.Append(" DEFAULT ").Append(column.Default);
            }

            if (column.NotNull)
                line.Append(" NOT NULL");

            lines.Add(line.ToString());
        }

        lines.AddRange(constraints.Select(c => "    " + c));

        create.Add(new SqlStatement(
            $"CREATE {(persistence == "u" ? "UNLOGGED " : "")}TABLE {table} (\n{string.Join(",\n", lines)}\n)"));

        foreach (var seq in owned)
            create.Add(new SqlStatement($"ALTER SEQUENCE {seq.Name} OWNED BY {table}.{quote(seq.Column)}"));

        create.AddRange(indexes.Select(i => new SqlStatement(i)));
        create.AddRange(triggers.Select(t => new SqlStatement(t)));

        if (tableComment is not null)
            create.Add(new SqlStatement($"COMMENT ON TABLE {table} IS {Literal(tableComment)}"));

        foreach (var column in columns.Where(c => c.Comment is not null))
            create.Add(new SqlStatement($"COMMENT ON COLUMN {table}.{quote(column.Name)} IS {Literal(column.Comment!)}"));

        // After the rows go in with their own keys, each sequence moves past the highest one.
        var afterRows = sequences
            .Select(s => new SqlStatement(
                $"SELECT setval(pg_get_serial_sequence({Literal(table)}, {Literal(s.Column)}), MAX({quote(s.Column)})) " +
                $"FROM {table} HAVING MAX({quote(s.Column)}) IS NOT NULL"))
            .ToList();

        return new TableDefinition
        {
            Create = create,
            AfterRows = afterRows,
            InsertModifier = columns.Any(c => c.Identity == 'a') ? "OVERRIDING SYSTEM VALUE" : null,
            Notes = notes,
        };
    }

    private static char FirstChar(DbDataReader r, int ordinal) =>
        r.IsDBNull(ordinal) || r.GetString(ordinal) is not { Length: > 0 } s ? '\0' : s[0];

    private static string Literal(string text) => "'" + text.Replace("'", "''") + "'";
}
