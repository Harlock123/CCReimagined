using System.Data.Common;
using CCReimagined.Core.Model;
using CCReimagined.Core.Scripting;
using Oracle.ManagedDataAccess.Client;

namespace CCReimagined.Core.Providers;

public sealed partial class OracleProvider
{
    public SqlScriptDialect ScriptDialect => _scriptDialect ??= new OracleScriptDialect(CodegenProfile);
    private SqlScriptDialect? _scriptDialect;

    public async Task<DbConnection> OpenConnectionAsync(string cs, CancellationToken ct = default)
    {
        var cn = new OracleConnection(cs);
        await cn.OpenAsync(ct);
        return cn;
    }

    /// <summary>
    /// DBMS_METADATA writes Oracle's own DDL. Storage, tablespace and segment clauses are turned
    /// off so the script fits any database, not just this one. Indexes that a constraint made come
    /// with the table; the others are fetched one by one. An identity column GENERATED ALWAYS won't
    /// take the rows' own keys, so the rows go in with it switched to BY DEFAULT, and afterwards
    /// it's switched back and told to carry on past the highest key (START WITH LIMIT VALUE).
    /// </summary>
    public async Task<TableDefinition> ScriptTableDefinitionAsync(
        DbConnection cn, TableSchema schema, CancellationToken ct = default)
    {
        var owner = schema.Table.Schema;
        if (string.IsNullOrEmpty(owner))
        {
            await using var cmd = AdoHelpers.Command(cn, "SELECT SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA') FROM dual");
            owner = await cmd.ExecuteScalarAsync(ct) as string ?? "";
        }

        var name = schema.Table.Name;
        var table = CodegenProfile.QualifyRelation(schema.Table with { Schema = owner });
        var quote = CodegenProfile.QuoteIdentifier;

        const string transforms = """
            BEGIN
                DBMS_METADATA.SET_TRANSFORM_PARAM(DBMS_METADATA.SESSION_TRANSFORM, 'SEGMENT_ATTRIBUTES', FALSE);
                DBMS_METADATA.SET_TRANSFORM_PARAM(DBMS_METADATA.SESSION_TRANSFORM, 'STORAGE', FALSE);
                DBMS_METADATA.SET_TRANSFORM_PARAM(DBMS_METADATA.SESSION_TRANSFORM, 'TABLESPACE', FALSE);
                DBMS_METADATA.SET_TRANSFORM_PARAM(DBMS_METADATA.SESSION_TRANSFORM, 'SQLTERMINATOR', FALSE);
                DBMS_METADATA.SET_TRANSFORM_PARAM(DBMS_METADATA.SESSION_TRANSFORM, 'PRETTY', TRUE);
                DBMS_METADATA.SET_TRANSFORM_PARAM(DBMS_METADATA.SESSION_TRANSFORM, 'CONSTRAINTS', TRUE);
                DBMS_METADATA.SET_TRANSFORM_PARAM(DBMS_METADATA.SESSION_TRANSFORM, 'REF_CONSTRAINTS', TRUE);
            END;
            """;

        var create = new List<SqlStatement>();

        await using (var cmd = AdoHelpers.Command(cn, transforms))
            await cmd.ExecuteNonQueryAsync(ct);

        try
        {
            try
            {
                await using var cmd = AdoHelpers.Command(cn,
                    "SELECT DBMS_METADATA.GET_DDL('TABLE', :name, :owner) FROM dual", (":name", name), (":owner", owner));
                create.Add(new SqlStatement(((string)(await cmd.ExecuteScalarAsync(ct))!).Trim()));
            }
            catch (OracleException ex) when (ex.Number == 31603)
            {
                throw new InvalidOperationException(
                    $"Oracle won't describe {schema.Table.QualifiedName} to this user. Scripting another schema's table " +
                    "needs the SELECT_CATALOG_ROLE role.", ex);
            }

            const string indexSql = """
                SELECT DBMS_METADATA.GET_DDL('INDEX', i.index_name, i.owner)
                FROM all_indexes i
                WHERE i.table_owner = :owner AND i.table_name = :name
                  AND i.generated = 'N' AND i.index_type <> 'LOB'
                  AND NOT EXISTS (
                      SELECT 1 FROM all_constraints c
                      WHERE c.owner = i.table_owner AND c.table_name = i.table_name AND c.index_name = i.index_name)
                ORDER BY i.index_name
                """;

            foreach (var ddl in await AdoHelpers.ReadStringsAsync(cn, indexSql, ct, (":owner", owner), (":name", name)))
                create.Add(new SqlStatement(ddl.Trim()));
        }
        finally
        {
            await using var reset = AdoHelpers.Command(cn,
                "BEGIN DBMS_METADATA.SET_TRANSFORM_PARAM(DBMS_METADATA.SESSION_TRANSFORM, 'DEFAULT'); END;");
            await reset.ExecuteNonQueryAsync(CancellationToken.None);
        }

        // ---- comments
        const string tableCommentSql = """
            SELECT comments FROM all_tab_comments
            WHERE owner = :owner AND table_name = :name AND comments IS NOT NULL
            """;

        foreach (var comment in await AdoHelpers.ReadStringsAsync(cn, tableCommentSql, ct, (":owner", owner), (":name", name)))
            create.Add(new SqlStatement($"COMMENT ON TABLE {table} IS '{comment.Replace("'", "''")}'"));

        const string columnCommentSql = """
            SELECT column_name, comments FROM all_col_comments
            WHERE owner = :owner AND table_name = :name AND comments IS NOT NULL
            ORDER BY column_name
            """;

        await using (var cmd = AdoHelpers.Command(cn, columnCommentSql, (":owner", owner), (":name", name)))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                create.Add(new SqlStatement(
                    $"COMMENT ON COLUMN {table}.{quote(r.GetString(0))} IS '{r.GetString(1).Replace("'", "''")}'"));
            }
        }

        // ---- identity columns, for the rows
        const string identitySql = """
            SELECT i.column_name, i.generation_type, NVL(c.default_on_null, 'NO')
            FROM all_tab_identity_cols i
            JOIN all_tab_columns c
                ON c.owner = i.owner AND c.table_name = i.table_name AND c.column_name = i.column_name
            WHERE i.owner = :owner AND i.table_name = :name
            """;

        var beforeRows = new List<SqlStatement>();
        var afterRows = new List<SqlStatement>();

        await using (var cmd = AdoHelpers.Command(cn, identitySql, (":owner", owner), (":name", name)))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var column = quote(r.GetString(0));
                var always = r.GetString(1) == "ALWAYS";
                var onNull = r.GetString(2) == "YES" ? " ON NULL" : "";

                if (always)
                    beforeRows.Add(new SqlStatement($"ALTER TABLE {table} MODIFY ({column} GENERATED BY DEFAULT AS IDENTITY)"));

                afterRows.Add(new SqlStatement(
                    $"ALTER TABLE {table} MODIFY ({column} GENERATED {(always ? "ALWAYS" : "BY DEFAULT" + onNull)} " +
                    "AS IDENTITY (START WITH LIMIT VALUE))"));
            }
        }

        // ---- triggers are named, not scripted
        const string triggerSql = """
            SELECT trigger_name FROM all_triggers
            WHERE table_owner = :owner AND table_name = :name
            ORDER BY trigger_name
            """;

        var triggers = await AdoHelpers.ReadStringsAsync(cn, triggerSql, ct, (":owner", owner), (":name", name));
        var notes = new List<string>();
        if (triggers.Count > 0)
            notes.Add($"Triggers aren't included; re-create them after running this: {string.Join(", ", triggers)}.");

        return new TableDefinition
        {
            Create = create,
            BeforeRows = beforeRows,
            AfterRows = afterRows,
            Notes = notes,
        };
    }
}
