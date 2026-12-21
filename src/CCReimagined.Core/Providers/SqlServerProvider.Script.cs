using System.Data.Common;
using System.Text;
using CCReimagined.Core.Model;
using CCReimagined.Core.Scripting;
using Microsoft.Data.SqlClient;

namespace CCReimagined.Core.Providers;

public sealed partial class SqlServerProvider
{
    public SqlScriptDialect ScriptDialect => _scriptDialect ??= new SqlServerScriptDialect(CodegenProfile);
    private SqlScriptDialect? _scriptDialect;

    public async Task<DbConnection> OpenConnectionAsync(string cs, CancellationToken ct = default)
    {
        var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        return cn;
    }

    private sealed record SsIndexColumn(string Column, bool Descending, bool Included);

    private sealed record SsForeignKey(int Id, string Head, string Target, string Actions, List<string> From, List<string> To);

    private sealed record SsIndex(
        int Id, string Name, string Type, bool Unique, bool PrimaryKey, bool UniqueConstraint, bool SystemNamed,
        string? Filter, List<SsIndexColumn> Columns);

    /// <summary>
    /// SQL Server can't write a table's DDL from T-SQL (Management Studio uses SMO), so this
    /// assembles it from the sys catalog views: columns with identity, computed definitions,
    /// collations and defaults; the primary key and unique constraints with their indexes;
    /// checks; foreign keys; and the other row-store indexes. Constraint names SQL Server made
    /// up (DF__orders__qty__3B75D760) are left for it to make up again.
    /// </summary>
    public async Task<TableDefinition> ScriptTableDefinitionAsync(
        DbConnection cn, TableSchema schema, CancellationToken ct = default)
    {
        var table = CodegenProfile.QualifyRelation(schema.Table);
        var rel = ("@rel", (object?)table);
        var quote = CodegenProfile.QuoteIdentifier;
        var notes = new List<string>();
        var notInserted = new List<string>();

        // ---- the table and the database's default collation
        const string tableSql = """
            SELECT t.temporal_type, t.is_memory_optimized,
                   CONVERT(sysname, DATABASEPROPERTYEX(DB_NAME(), 'Collation'))
            FROM sys.tables t
            WHERE t.object_id = OBJECT_ID(@rel)
            """;

        string? databaseCollation;
        await using (var cmd = AdoHelpers.Command(cn, tableSql, rel))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct))
                throw new InvalidOperationException($"SQL Server has no table {schema.Table.QualifiedName}.");

            if (Convert.ToInt32(r.GetValue(0)) != 0)
                notes.Add("This is a system-versioned (temporal) table: its history table and period aren't included.");
            if (r.GetBoolean(1))
                notes.Add("This is a memory-optimized table; it's re-created as an ordinary one.");
            databaseCollation = r.IsDBNull(2) ? null : r.GetString(2);
        }

        // ---- columns
        const string columnSql = """
            SELECT c.name,
                   TYPE_NAME(c.user_type_id), t.is_user_defined, SCHEMA_NAME(t.schema_id),
                   c.max_length, c.precision, c.scale, c.is_nullable,
                   c.is_identity, CONVERT(bigint, ic.seed_value), CONVERT(bigint, ic.increment_value),
                   c.is_computed, cc.definition, CONVERT(bit, COALESCE(cc.is_persisted, 0)),
                   c.collation_name,
                   dc.name, dc.definition, CONVERT(bit, COALESCE(dc.is_system_named, 1)),
                   c.is_rowguidcol, c.is_sparse, c.generated_always_type
            FROM sys.columns c
            JOIN sys.types t ON t.user_type_id = c.user_type_id
            LEFT JOIN sys.identity_columns ic ON ic.object_id = c.object_id AND ic.column_id = c.column_id
            LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
            LEFT JOIN sys.default_constraints dc ON dc.object_id = c.default_object_id
            WHERE c.object_id = OBJECT_ID(@rel)
            ORDER BY c.column_id
            """;

        var lines = new List<string>();
        var hasIdentity = false;
        string? periodStart = null, periodEnd = null;

        await using (var cmd = AdoHelpers.Command(cn, columnSql, rel))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var name = r.GetString(0);
                var line = new StringBuilder($"    {quote(name)} ");

                if (r.GetBoolean(11))
                {
                    line.Append($"AS {r.GetString(12)}");
                    if (r.GetBoolean(13))
                        line.Append(" PERSISTED").Append(r.GetBoolean(7) ? "" : " NOT NULL");
                    lines.Add(line.ToString());
                    continue;
                }

                var typeName = r.GetString(1);
                line.Append(r.GetBoolean(2)
                    ? $"{quote(r.GetString(3))}.{quote(typeName)}"
                    : TypeText(typeName, r.GetInt16(4), r.GetByte(5), r.GetByte(6)));

                if (!r.IsDBNull(14) && databaseCollation is not null && r.GetString(14) != databaseCollation)
                    line.Append(" COLLATE ").Append(r.GetString(14));

                if (r.GetBoolean(19))
                    line.Append(" SPARSE");

                if (r.GetBoolean(8))
                {
                    hasIdentity = true;
                    line.Append($" IDENTITY({r.GetInt64(9)}, {r.GetInt64(10)})");
                }

                if (r.GetBoolean(18))
                    line.Append(" ROWGUIDCOL");

                // 1 and 2 are a system-versioned table's period columns, which the engine sets itself.
                switch (Convert.ToInt32(r.GetValue(20)))
                {
                    case 1:
                        line.Append(" GENERATED ALWAYS AS ROW START");
                        periodStart = name;
                        notInserted.Add(name);
                        break;
                    case 2:
                        line.Append(" GENERATED ALWAYS AS ROW END");
                        periodEnd = name;
                        notInserted.Add(name);
                        break;
                }

                line.Append(r.GetBoolean(7) ? " NULL" : " NOT NULL");

                if (!r.IsDBNull(16))
                {
                    line.Append(r.GetBoolean(17) ? "" : $" CONSTRAINT {quote(r.GetString(15))}");
                    line.Append(" DEFAULT ").Append(r.GetString(16));
                }

                lines.Add(line.ToString());
            }
        }

        if (periodStart is not null && periodEnd is not null)
            lines.Add($"    PERIOD FOR SYSTEM_TIME ({quote(periodStart)}, {quote(periodEnd)})");

        // ---- indexes, including the ones behind the primary key and unique constraints
        const string indexSql = """
            SELECT i.index_id, i.name, i.type_desc, i.is_unique, i.is_primary_key, i.is_unique_constraint,
                   CONVERT(bit, COALESCE(kc.is_system_named, 0)), i.filter_definition,
                   c.name, ic.is_descending_key, ic.is_included_column, ic.key_ordinal
            FROM sys.indexes i
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            LEFT JOIN sys.key_constraints kc ON kc.parent_object_id = i.object_id AND kc.unique_index_id = i.index_id
            WHERE i.object_id = OBJECT_ID(@rel) AND i.is_hypothetical = 0 AND i.index_id > 0
            ORDER BY i.index_id, ic.is_included_column, ic.key_ordinal, ic.index_column_id
            """;

        var indexes = new List<SsIndex>();
        await using (var cmd = AdoHelpers.Command(cn, indexSql, rel))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var id = r.GetInt32(0);
                if (indexes.Count == 0 || indexes[^1].Id != id)
                {
                    indexes.Add(new SsIndex(id, r.GetString(1), r.GetString(2), r.GetBoolean(3), r.GetBoolean(4),
                        r.GetBoolean(5), r.GetBoolean(6), r.IsDBNull(7) ? null : r.GetString(7), []));
                }

                var included = r.GetBoolean(10);

                // key_ordinal 0 on a key column is a partitioning column, not part of the key.
                if (included || Convert.ToInt32(r.GetValue(11)) > 0)
                    indexes[^1].Columns.Add(new SsIndexColumn(r.GetString(8), r.GetBoolean(9), included));
            }
        }

        string KeyList(SsIndex index) => string.Join(", ", index.Columns.Where(c => !c.Included)
            .Select(c => $"{quote(c.Column)} {(c.Descending ? "DESC" : "ASC")}"));

        foreach (var key in indexes.Where(i => i.PrimaryKey || i.UniqueConstraint))
        {
            lines.Add("    " + (key.SystemNamed ? "" : $"CONSTRAINT {quote(key.Name)} ") +
                      $"{(key.PrimaryKey ? "PRIMARY KEY" : "UNIQUE")} {key.Type} ({KeyList(key)})");
        }

        // ---- checks
        const string checkSql = """
            SELECT name, definition, is_system_named
            FROM sys.check_constraints
            WHERE parent_object_id = OBJECT_ID(@rel)
            ORDER BY name
            """;

        await using (var cmd = AdoHelpers.Command(cn, checkSql, rel))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
                lines.Add("    " + (r.GetBoolean(2) ? "" : $"CONSTRAINT {quote(r.GetString(0))} ") + $"CHECK {r.GetString(1)}");
        }

        // ---- foreign keys
        const string foreignKeySql = """
            SELECT fk.object_id, fk.name, fk.is_system_named,
                   OBJECT_SCHEMA_NAME(fk.referenced_object_id), OBJECT_NAME(fk.referenced_object_id),
                   fk.delete_referential_action, fk.update_referential_action,
                   pc.name, rc.name
            FROM sys.foreign_keys fk
            JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
            JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
            JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
            WHERE fk.parent_object_id = OBJECT_ID(@rel)
            ORDER BY fk.name, fkc.constraint_column_id
            """;

        var foreignKeys = new List<SsForeignKey>();
        await using (var cmd = AdoHelpers.Command(cn, foreignKeySql, rel))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var id = r.GetInt32(0);
                if (foreignKeys.Count == 0 || foreignKeys[^1].Id != id)
                {
                    foreignKeys.Add(new SsForeignKey(
                        id,
                        r.GetBoolean(2) ? "" : $"CONSTRAINT {quote(r.GetString(1))} ",
                        $"{quote(r.GetString(3))}.{quote(r.GetString(4))}",
                        Action("DELETE", Convert.ToInt32(r.GetValue(5))) + Action("UPDATE", Convert.ToInt32(r.GetValue(6))),
                        [],
                        []));
                }

                foreignKeys[^1].From.Add(quote(r.GetString(7)));
                foreignKeys[^1].To.Add(quote(r.GetString(8)));
            }
        }

        lines.AddRange(foreignKeys.Select(fk =>
            $"    {fk.Head}FOREIGN KEY ({string.Join(", ", fk.From)}) REFERENCES {fk.Target} ({string.Join(", ", fk.To)}){fk.Actions}"));

        var create = new List<SqlStatement>
        {
            new($"CREATE TABLE {table} (\n{string.Join(",\n", lines)}\n)"),
        };

        // ---- the other indexes
        foreach (var index in indexes.Where(i => !i.PrimaryKey && !i.UniqueConstraint))
        {
            if (index.Type is not ("CLUSTERED" or "NONCLUSTERED"))
            {
                notes.Add($"The {index.Type.ToLowerInvariant().Replace('_', ' ')} index {index.Name} isn't included.");
                continue;
            }

            var included = index.Columns.Where(c => c.Included).Select(c => quote(c.Column)).ToList();
            create.Add(new SqlStatement(
                $"CREATE {(index.Unique ? "UNIQUE " : "")}{index.Type} INDEX {quote(index.Name)} ON {table} ({KeyList(index)})" +
                (included.Count > 0 ? $" INCLUDE ({string.Join(", ", included)})" : "") +
                (index.Filter is not null ? $" WHERE {index.Filter}" : "")));
        }

        // ---- triggers are named, not scripted: each needs a batch of its own
        const string triggerSql = """
            SELECT name FROM sys.triggers WHERE parent_id = OBJECT_ID(@rel) ORDER BY name
            """;

        var triggers = await AdoHelpers.ReadStringsAsync(cn, triggerSql, ct, rel);
        if (triggers.Count > 0)
            notes.Add($"Triggers aren't included; re-create them after running this: {string.Join(", ", triggers)}.");

        return new TableDefinition
        {
            Create = create,
            BeforeRows = hasIdentity ? [new SqlStatement($"SET IDENTITY_INSERT {table} ON")] : [],
            AfterRows = hasIdentity ? [new SqlStatement($"SET IDENTITY_INSERT {table} OFF")] : [],
            ColumnsNotInserted = notInserted,
            Notes = notes,
        };
    }

    /// <summary>The type as DDL spells it: lengths in characters (MAX for -1), precision and scale where they count.</summary>
    internal static string TypeText(string type, short maxLength, byte precision, byte scale) => type.ToLowerInvariant() switch
    {
        "varchar" or "char" or "varbinary" or "binary" => $"{type}({(maxLength == -1 ? "MAX" : maxLength.ToString())})",
        "nvarchar" or "nchar" => $"{type}({(maxLength == -1 ? "MAX" : (maxLength / 2).ToString())})",
        "decimal" or "numeric" => $"{type}({precision}, {scale})",
        "datetime2" or "time" or "datetimeoffset" => $"{type}({scale})",
        "float" when precision != 53 => $"float({precision})",
        // The catalog still calls it by its deprecated synonym.
        "timestamp" => "rowversion",
        _ => type,
    };

    private static string Action(string on, int action) => action switch
    {
        1 => $" ON {on} CASCADE",
        2 => $" ON {on} SET NULL",
        3 => $" ON {on} SET DEFAULT",
        _ => "",
    };
}
