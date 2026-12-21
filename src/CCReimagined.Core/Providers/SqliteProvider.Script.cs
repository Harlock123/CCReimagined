using System.Data.Common;
using CCReimagined.Core.Model;
using CCReimagined.Core.Scripting;
using Microsoft.Data.Sqlite;

namespace CCReimagined.Core.Providers;

public sealed partial class SqliteProvider
{
    public SqlScriptDialect ScriptDialect => _scriptDialect ??= new SqliteScriptDialect(CodegenProfile);
    private SqlScriptDialect? _scriptDialect;

    public async Task<DbConnection> OpenConnectionAsync(string cs, CancellationToken ct = default)
    {
        var cn = new SqliteConnection(cs);
        await cn.OpenAsync(ct);
        return cn;
    }

    /// <summary>
    /// SQLite keeps the text each object was created with, so the table, its indexes and its
    /// triggers come back exactly as they were written. Indexes SQLite made itself (for a
    /// PRIMARY KEY or UNIQUE) have no text and come back with the table.
    /// </summary>
    public async Task<TableDefinition> ScriptTableDefinitionAsync(
        DbConnection cn, TableSchema schema, CancellationToken ct = default)
    {
        const string sql = """
            SELECT type, sql
            FROM sqlite_master
            WHERE tbl_name = @table AND sql IS NOT NULL
            ORDER BY CASE type WHEN 'table' THEN 0 WHEN 'index' THEN 1 ELSE 2 END, name
            """;

        var create = new List<SqlStatement>();

        await using (var cmd = AdoHelpers.Command(cn, sql, ("@table", schema.Table.Name)))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
                create.Add(new SqlStatement(r.GetString(1).Trim()));
        }

        if (create.Count == 0)
            throw new InvalidOperationException($"SQLite has no definition for {schema.Table.QualifiedName}.");

        return new TableDefinition { Create = create };
    }
}
