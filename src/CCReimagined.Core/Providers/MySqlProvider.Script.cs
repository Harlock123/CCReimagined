using System.Data.Common;
using CCReimagined.Core.Model;
using CCReimagined.Core.Scripting;
using MySqlConnector;

namespace CCReimagined.Core.Providers;

public sealed partial class MySqlProvider
{
    public SqlScriptDialect ScriptDialect => _scriptDialect ??= new MySqlScriptDialect(CodegenProfile);
    private SqlScriptDialect? _scriptDialect;

    public async Task<DbConnection> OpenConnectionAsync(string cs, CancellationToken ct = default)
    {
        var cn = new MySqlConnection(cs);
        await cn.OpenAsync(ct);
        return cn;
    }

    /// <summary>
    /// SHOW CREATE TABLE is the server's own answer, with every index, key and table option.
    /// An AUTO_INCREMENT already set carries on from there; inserting the rows with their keys
    /// moves it past the highest one anyway.
    /// </summary>
    public async Task<TableDefinition> ScriptTableDefinitionAsync(
        DbConnection cn, TableSchema schema, CancellationToken ct = default)
    {
        string create;

        await using (var cmd = AdoHelpers.Command(cn, $"SHOW CREATE TABLE {CodegenProfile.QualifyRelation(schema.Table)}"))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct))
                throw new InvalidOperationException($"MySQL has no definition for {schema.Table.QualifiedName}.");

            create = r.GetString(1);
        }

        // Triggers would need DELIMITER, which only the mysql client understands, so they're named instead.
        const string triggerSql = """
            SELECT trigger_name
            FROM information_schema.triggers
            WHERE event_object_schema = COALESCE(@schema, DATABASE()) AND event_object_table = @table
            ORDER BY trigger_name
            """;

        var triggers = await AdoHelpers.ReadStringsAsync(cn, triggerSql, ct,
            ("@schema", schema.Table.Schema), ("@table", schema.Table.Name));

        var notes = new List<string>();
        if (triggers.Count > 0)
            notes.Add($"Triggers aren't included; re-create them after running this: {string.Join(", ", triggers)}.");

        return new TableDefinition { Create = [new SqlStatement(create)], Notes = notes };
    }
}
