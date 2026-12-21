using System.Collections;
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using CCReimagined.Core.Model;
using CCReimagined.Core.Providers;
using CCReimagined.Core.Scripting;
using Microsoft.Data.Sqlite;

namespace CCReimagined.Core.Tests;

/// <summary>
/// The proof that a drop and re-create script works: build a table full of awkward values on a
/// real engine, script it with its rows, run the script, and check that the definition and every
/// value came back unchanged, and that the key carries on past the restored rows. SQLite runs
/// everywhere; the server engines run when they answer (CI starts them all).
/// </summary>
[Collection("live-servers")]
public sealed partial class TableScriptRoundTripTests : IDisposable
{
    private readonly string _sqlitePath = Path.Combine(Path.GetTempPath(), $"ccr-script-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_sqlitePath))
            File.Delete(_sqlitePath);
    }

    /// <summary>One engine: how to reach it, the parent and child tables to build, and what to check.</summary>
    private sealed record Case(
        IDatabaseProvider Provider,
        Func<string, string, string[]> Setup,
        Func<string, string> InsertWithDefaultKey,
        string[] IgnoredColumns,
        Func<string, string>? NormalizeDefinition = null);

    public static IEnumerable<object[]> Engines() =>
        [["SQLite"], ["PostgreSQL"], ["MySQL"], ["MariaDB"], ["SQL Server"], ["Oracle"]];

    private async Task<string?> ConnectionStringAsync(string engine)
    {
        if (engine == "SQLite")
            return new SqliteConnectionStringBuilder { DataSource = _sqlitePath, Mode = SqliteOpenMode.ReadWriteCreate }.ConnectionString;

        var target = LiveServers.All().Select(t => (LiveTarget)t[0]).Single(t => t.Label == engine);
        return await LiveServers.ReachableConnectionStringAsync(target);
    }

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task Script_with_rows_brings_back_the_table_and_its_data(string engine)
    {
        var cs = await ConnectionStringAsync(engine);
        Skip.If(cs is null, $"{engine} is not reachable.");

        var test = Cases[engine];
        var provider = test.Provider;
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var (parent, child) = ($"ccr_sp_{suffix}", $"ccr_sc_{suffix}");

        foreach (var sql in test.Setup(parent, child))
            await ExecuteAsync(provider, cs!, sql);

        var parentRef = await FindAsync(provider, cs!, parent);
        var childRef = await FindAsync(provider, cs!, child);

        try
        {
            var schema = await provider.GetTableSchemaAsync(cs!, childRef);
            var definitionBefore = await DefinitionAsync(provider, cs!, schema, test);
            var rowsBefore = await SnapshotAsync(provider, cs!, schema, test);
            Assert.Equal(3, rowsBefore.Count);

            var script = await TableScripter.ScriptAsync(provider, cs!, schema, new TableScriptOptions
            {
                IncludeRows = true,
                SourceDescription = $"{engine} round trip",
            });

            Assert.Equal(3, script.RowCount);
            Assert.Equal(3, script.RowsScripted);
            Assert.False(script.IsTruncated);
            Assert.Contains("INSERT INTO", script.Text);

            // CCR_DUMP_DIR, as for the sample classes: write the script out to read.
            if (Environment.GetEnvironmentVariable("CCR_DUMP_DIR") is { Length: > 0 } dump)
            {
                Directory.CreateDirectory(dump);
                await File.WriteAllTextAsync(Path.Combine(dump, $"recreate-{engine.Replace(' ', '-').ToLowerInvariant()}.sql"), script.Text);
            }

            // Twice: the drop has to cope with the table it made itself.
            await RunAsync(provider, cs!, script);
            await RunAsync(provider, cs!, script);

            var schemaAfter = await provider.GetTableSchemaAsync(cs!, childRef);
            Assert.Equal(Describe(schema), Describe(schemaAfter));
            Assert.Equal(definitionBefore, await DefinitionAsync(provider, cs!, schemaAfter, test));
            Assert.Equal(rowsBefore, await SnapshotAsync(provider, cs!, schemaAfter, test));

            // The key has to carry on past the rows that came back, not collide with them.
            await ExecuteAsync(provider, cs!, test.InsertWithDefaultKey(Qualify(provider, childRef)));
            Assert.Equal(4, (await SnapshotAsync(provider, cs!, schemaAfter, test)).Count);
        }
        finally
        {
            await TryExecuteAsync(provider, cs!, provider.ScriptDialect.DropTable(childRef).Sql);
            await TryExecuteAsync(provider, cs!, provider.ScriptDialect.DropTable(parentRef).Sql);
        }
    }

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task Script_without_rows_brings_back_an_empty_table(string engine)
    {
        var cs = await ConnectionStringAsync(engine);
        Skip.If(cs is null, $"{engine} is not reachable.");

        var test = Cases[engine];
        var provider = test.Provider;
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var (parent, child) = ($"ccr_sp_{suffix}", $"ccr_sc_{suffix}");

        foreach (var sql in test.Setup(parent, child))
            await ExecuteAsync(provider, cs!, sql);

        var parentRef = await FindAsync(provider, cs!, parent);
        var childRef = await FindAsync(provider, cs!, child);

        try
        {
            var schema = await provider.GetTableSchemaAsync(cs!, childRef);
            var script = await TableScripter.ScriptAsync(provider, cs!, schema, new TableScriptOptions());

            Assert.Null(script.RowCount);
            Assert.DoesNotContain("INSERT INTO", script.Text);

            await RunAsync(provider, cs!, script);

            Assert.Empty(await SnapshotAsync(provider, cs!, schema, test));
            await ExecuteAsync(provider, cs!, test.InsertWithDefaultKey(Qualify(provider, childRef)));
            Assert.Single(await SnapshotAsync(provider, cs!, schema, test));
        }
        finally
        {
            await TryExecuteAsync(provider, cs!, provider.ScriptDialect.DropTable(childRef).Sql);
            await TryExecuteAsync(provider, cs!, provider.ScriptDialect.DropTable(parentRef).Sql);
        }
    }

    [Fact]
    public async Task Row_limit_scripts_the_first_rows_and_says_so()
    {
        var cs = (await ConnectionStringAsync("SQLite"))!;
        var provider = ProviderRegistry.ById("sqlite");

        foreach (var sql in Cases["SQLite"].Setup("p", "c"))
            await ExecuteAsync(provider, cs, sql);

        var schema = await provider.GetTableSchemaAsync(cs, new TableRef(null, "c"));
        var script = await TableScripter.ScriptAsync(provider, cs, schema, new TableScriptOptions { IncludeRows = true, MaxRows = 2 });

        Assert.Equal(3, script.RowCount);
        Assert.Equal(2, script.RowsScripted);
        Assert.True(script.IsTruncated);
        Assert.Contains("Only the first 2 of 3 rows are included.", script.Text);
        Assert.Equal(2, Regex.Matches(script.Text, "^INSERT INTO", RegexOptions.Multiline).Count);
    }

    [Fact]
    public async Task A_view_is_refused()
    {
        var cs = (await ConnectionStringAsync("SQLite"))!;
        var provider = ProviderRegistry.ById("sqlite");
        await ExecuteAsync(provider, cs, "CREATE VIEW v AS SELECT 1 AS one");

        var schema = await provider.GetTableSchemaAsync(cs, new TableRef(null, "v", RelationKind.View));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TableScripter.ScriptAsync(provider, cs, schema, new TableScriptOptions()));
    }

    [Fact]
    public async Task Script_text_has_a_header_sections_and_terminators()
    {
        var cs = (await ConnectionStringAsync("SQLite"))!;
        var provider = ProviderRegistry.ById("sqlite");

        foreach (var sql in Cases["SQLite"].Setup("p", "c"))
            await ExecuteAsync(provider, cs, sql);

        var schema = await provider.GetTableSchemaAsync(cs, new TableRef(null, "c"));
        var script = await TableScripter.ScriptAsync(provider, cs, schema, new TableScriptOptions
        {
            IncludeRows = true,
            SourceDescription = "SQLite — test.db",
            GeneratedAt = new DateTimeOffset(2026, 12, 21, 9, 30, 0, TimeSpan.Zero),
        });

        Assert.StartsWith("-- Drop and re-create c\n-- From SQLite — test.db\n-- Written by CCReimagined on 2026-12-21 09:30\n", script.Text);
        Assert.Contains("-- Drop\nDROP TABLE IF EXISTS \"c\";\n", script.Text);
        Assert.Contains("-- Re-create\nCREATE TABLE c (", script.Text);
        Assert.Contains("CREATE INDEX c_name ON c (name);", script.Text);
        Assert.Contains("-- 3 rows\nINSERT INTO \"c\" (", script.Text);
        Assert.Contains("Note: name_len isn't in the INSERT statements: the database fills it in.", script.Text);
        Assert.DoesNotContain("\"name_len\"", script.Text.Split("-- 3 rows")[1]);
    }

    // ------------------------------------------------------------------ engines

    private static readonly Dictionary<string, Case> Cases = new()
    {
        ["SQLite"] = new Case(
            ProviderRegistry.ById("sqlite"),
            (p, c) =>
            [
                $"CREATE TABLE {p} (id INTEGER PRIMARY KEY, label TEXT NOT NULL)",
                $"INSERT INTO {p} VALUES (1, 'one'), (2, 'two')",
                $"""
                CREATE TABLE {c} (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    parent_id INTEGER REFERENCES {p}(id) ON DELETE CASCADE,
                    name TEXT NOT NULL DEFAULT 'unnamed',
                    notes TEXT,
                    amount NUMERIC CHECK (amount > -1000000),
                    ratio REAL,
                    active INTEGER NOT NULL DEFAULT 1,
                    born TEXT,
                    blob BLOB,
                    name_len INTEGER GENERATED ALWAYS AS (length(name)) VIRTUAL
                )
                """,
                $"CREATE INDEX {c}_name ON {c} (name)",
                $"CREATE TRIGGER {c}_touch AFTER UPDATE ON {c} BEGIN SELECT 1; END",
                $"""
                INSERT INTO {c} (parent_id, name, notes, amount, ratio, active, born, blob) VALUES
                    (1, 'O''Brien', 'line one' || char(10) || 'line two', 12345.67, 0.1, 1, '2024-02-29', X'00FF10'),
                    (2, 'C:\temp\x', '', -0.5, 2.0, 0, NULL, X''),
                    (NULL, 'Zoë – 東京 😀', {Repeat("sqlite", 5000)}, NULL, 1e-300, 1, NULL, NULL)
                """,
            ],
            c => $"INSERT INTO {c} (name) VALUES ('after')",
            []),

        ["PostgreSQL"] = new Case(
            ProviderRegistry.ById("postgresql"),
            (p, c) =>
            [
                $"CREATE TABLE {p} (id integer PRIMARY KEY, label text NOT NULL)",
                $"INSERT INTO {p} VALUES (1, 'one'), (2, 'two')",
                $"""
                CREATE TABLE {c} (
                    id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                    serial_no serial NOT NULL,
                    parent_id integer REFERENCES {p}(id) ON DELETE CASCADE,
                    name varchar(60) NOT NULL DEFAULT 'unnamed',
                    notes text,
                    amount numeric(12,2) CHECK (amount > -1000000),
                    ratio double precision,
                    active boolean NOT NULL DEFAULT true,
                    born date,
                    seen timestamptz,
                    tags text[],
                    doc jsonb,
                    token uuid UNIQUE,
                    blob bytea,
                    name_len integer GENERATED ALWAYS AS (length(name)) STORED
                )
                """,
                $"CREATE INDEX {c}_name_idx ON {c} (lower(name))",
                $"COMMENT ON TABLE {c} IS 'Round trip''s table'",
                $"COMMENT ON COLUMN {c}.notes IS 'Free text'",
                $$"""
                INSERT INTO {{c}} (parent_id, name, notes, amount, ratio, active, born, seen, tags, doc, token, blob) VALUES
                    (1, 'O''Brien', E'line one\nline two', 12345.67, 0.1, true, '2024-02-29', '2024-02-29 13:45:01.123456+02',
                     ARRAY['a', 'b,c'], '{"k": [1, 2]}', 'a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11', '\x00ff10'),
                    (2, 'C:\temp\x', '', -0.5, 1e-300, false, NULL, NULL, '{}', 'null', NULL, ''::bytea),
                    (NULL, 'Zoë – 東京 😀', {{Repeat("postgresql", 5000)}}, NULL, 'NaN', true, '0001-01-01', '1999-12-31 23:59:59.999999+00',
                     NULL, NULL, NULL, NULL)
                """,
            ],
            c => $"INSERT INTO {c} (name) VALUES ('after')",
            []),

        ["MySQL"] = MySqlCase(),
        ["MariaDB"] = MySqlCase(),

        ["SQL Server"] = new Case(
            ProviderRegistry.ById("sqlserver"),
            (p, c) =>
            [
                $"CREATE TABLE {p} (id int PRIMARY KEY, label nvarchar(20) NOT NULL)",
                $"INSERT INTO {p} VALUES (1, N'one'), (2, N'two')",
                $"""
                CREATE TABLE {c} (
                    id int IDENTITY(1,1) CONSTRAINT PK_{c} PRIMARY KEY,
                    parent_id int NULL CONSTRAINT FK_{c}_parent REFERENCES {p}(id) ON DELETE CASCADE,
                    name nvarchar(60) NOT NULL CONSTRAINT DF_{c}_name DEFAULT N'unnamed',
                    code varchar(10) COLLATE Latin1_General_BIN NULL,
                    notes nvarchar(max) NULL,
                    amount decimal(12,2) NULL CHECK (amount > -1000000),
                    ratio float NULL,
                    active bit NOT NULL DEFAULT 1,
                    born date NULL,
                    stamp datetime NULL,
                    stamp2 datetime2(7) NULL,
                    seen datetimeoffset(7) NULL,
                    at time(7) NULL,
                    token uniqueidentifier NULL,
                    blob varbinary(max) NULL,
                    rv rowversion,
                    name_len AS LEN(name),
                    -- SQL Server's UNIQUE allows one NULL, so every row below has a token.
                    CONSTRAINT UQ_{c}_token UNIQUE (token)
                )
                """,
                $"CREATE INDEX IX_{c}_name ON {c} (name DESC) INCLUDE (amount) WHERE active = 1",
                $"""
                INSERT INTO {c} (parent_id, name, code, notes, amount, ratio, active, born, stamp, stamp2, seen, at, token, blob) VALUES
                    (1, N'O''Brien', 'ab', N'line one' + NCHAR(10) + N'line two', 12345.67, 0.1, 1, '2024-02-29',
                     '2024-02-29T13:45:01.123', '2024-02-29T13:45:01.1234567', '2024-02-29T13:45:01.1234567+02:00',
                     '13:45:01.1234567', 'A0EEBC99-9C0B-4EF8-BB6D-6BB9BD380A11', 0x00FF10),
                    (2, N'C:\temp\x', NULL, N'', -0.5, 1e-300, 0, NULL, NULL, NULL, NULL, NULL,
                     'B0EEBC99-9C0B-4EF8-BB6D-6BB9BD380A11', 0x),
                    (NULL, N'Zoë – 東京 😀', NULL, {Repeat("sqlserver", 5000)}, NULL, NULL, 1, '0001-01-01', NULL,
                     '0001-01-01', NULL, NULL, 'C0EEBC99-9C0B-4EF8-BB6D-6BB9BD380A11', NULL)
                """,
            ],
            c => $"INSERT INTO {c} (name) VALUES (N'after')",
            // A rowversion is the engine's own, new on every write.
            ["rv"]),

        ["Oracle"] = new Case(
            ProviderRegistry.ById("oracle"),
            (p, c) =>
            [
                $"CREATE TABLE {p} (id NUMBER(9) PRIMARY KEY, label VARCHAR2(20) NOT NULL)",
                $"INSERT INTO {p} VALUES (1, 'one')",
                $"INSERT INTO {p} VALUES (2, 'two')",
                $"""
                CREATE TABLE {c} (
                    id NUMBER(9) GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                    parent_id NUMBER(9) REFERENCES {p}(id) ON DELETE CASCADE,
                    name VARCHAR2(60) DEFAULT 'unnamed' NOT NULL,
                    wide NVARCHAR2(60),
                    notes CLOB,
                    amount NUMBER(12,2) CHECK (amount > -1000000),
                    big NUMBER(38),
                    ratio BINARY_DOUBLE,
                    active NUMBER(1) DEFAULT 1 NOT NULL,
                    born DATE,
                    stamp TIMESTAMP(9),
                    seen TIMESTAMP(6) WITH TIME ZONE,
                    span INTERVAL DAY(3) TO SECOND(6),
                    blob_ BLOB,
                    name_len NUMBER GENERATED ALWAYS AS (LENGTH(name)) VIRTUAL
                )
                """,
                $"CREATE INDEX {c}_ix ON {c} (UPPER(name))",
                $"COMMENT ON TABLE {c} IS 'Round trip''s table'",
                $"""
                INSERT INTO {c} (parent_id, name, wide, notes, amount, big, ratio, active, born, stamp, seen, span, blob_)
                VALUES (1, 'O''Brien', N'Zoë', 'line one' || CHR(10) || 'line two', 12345.67,
                        12345678901234567890123456789012345678, 0.1, 1, DATE '2024-02-29' + 0.5,
                        TIMESTAMP '2024-02-29 13:45:01.123456789', TIMESTAMP '2024-02-29 13:45:01.123456 +02:00',
                        INTERVAL '1 02:03:04.5' DAY TO SECOND, HEXTORAW('00FF10'))
                """,
                $"""
                INSERT INTO {c} (parent_id, name, notes, amount, big, ratio, active)
                VALUES (2, 'C:\temp\x & co', NULL, -0.5, -1, 1e-300, 0)
                """,
                $"""
                INSERT INTO {c} (name, notes, ratio, active)
                VALUES ('Zoë – 東京 😀', TO_CLOB(RPAD('x', 4000, 'x')) || RPAD('y', 1000, 'y'), BINARY_DOUBLE_NAN, 1)
                """,
            ],
            c => $"INSERT INTO {c} (name) VALUES ('after')",
            [],
            // The identity is told to start past the restored keys, which shows in its START WITH.
            ddl => StartWith().Replace(ddl, "START WITH n")),
    };

    private static Case MySqlCase() => new(
        ProviderRegistry.ById("mysql"),
        (p, c) =>
        [
            $"CREATE TABLE {p} (id INT PRIMARY KEY, label VARCHAR(20) NOT NULL) ENGINE=InnoDB",
            $"INSERT INTO {p} VALUES (1, 'one'), (2, 'two')",
            $"""
            CREATE TABLE {c} (
                id INT AUTO_INCREMENT PRIMARY KEY,
                parent_id INT NULL,
                name VARCHAR(60) NOT NULL DEFAULT 'unnamed',
                notes LONGTEXT,
                amount DECIMAL(12,2),
                ratio DOUBLE,
                active TINYINT(1) NOT NULL DEFAULT 1,
                born DATE,
                stamp DATETIME(6),
                at TIME(6),
                token CHAR(36),
                blob_ BLOB,
                name_len INT GENERATED ALWAYS AS (CHAR_LENGTH(name)) VIRTUAL,
                UNIQUE KEY uq_{c}_token (token),
                KEY ix_{c}_name (name),
                CONSTRAINT fk_{c}_parent FOREIGN KEY (parent_id) REFERENCES {p}(id) ON DELETE CASCADE,
                CONSTRAINT ck_{c}_amount CHECK (amount > -1000000)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4
            """,
            $"""
            INSERT INTO {c} (parent_id, name, notes, amount, ratio, active, born, stamp, at, token, blob_) VALUES
                (1, 'O''Brien', 'line one\nline two', 12345.67, 0.1, 1, '2024-02-29', '2024-02-29 13:45:01.123456',
                 '-838:59:59.000000', 'a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11', X'00FF10'),
                (2, 'C:\\temp\\x', '', -0.5, 1e-300, 0, NULL, NULL, NULL, NULL, X''),
                (NULL, 'Zoë – 東京 😀', {Repeat("mysql", 5000)}, NULL, NULL, 1, '1000-01-01', NULL, '25:00:00', NULL, NULL)
            """,
        ],
        c => $"INSERT INTO {c} (name) VALUES ('after')",
        []);

    private static string Repeat(string engine, int count) => engine switch
    {
        "sqlite" => $"replace(hex(zeroblob({count / 2})), '0', 'x')",
        "sqlserver" => $"REPLICATE(CONVERT(nvarchar(max), N'x'), {count})",
        _ => $"repeat('x', {count})",
    };

    [GeneratedRegex(@"START WITH \d+")]
    private static partial Regex StartWith();

    // ------------------------------------------------------------------ helpers

    private static string Qualify(IDatabaseProvider provider, TableRef table) => provider.CodegenProfile.QualifyRelation(table);

    /// <summary>The relation as the engine lists it (Oracle upper-cases an unquoted name; the others add a schema).</summary>
    private static async Task<TableRef> FindAsync(IDatabaseProvider provider, string cs, string name) =>
        (await provider.ListRelationsAsync(cs)).Single(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));

    private static async Task<string> DefinitionAsync(IDatabaseProvider provider, string cs, TableSchema schema, Case test)
    {
        await using var cn = await provider.OpenConnectionAsync(cs);
        var definition = await provider.ScriptTableDefinitionAsync(cn, schema);
        var text = string.Join("\n;\n", definition.Create.Select(s => s.Sql));
        return test.NormalizeDefinition?.Invoke(text) ?? text;
    }

    private static string Describe(TableSchema schema) => string.Join("\n", schema.Columns.Select(c =>
        $"{c.Name} {c.NativeTypeName} {c.MaxLength} {c.Precision} {c.Scale} null={c.IsNullable} auto={c.IsAutoGenerated} " +
        $"computed={c.IsComputed} pk={c.IsPrimaryKey} default={c.DefaultExpression}"));

    /// <summary>
    /// Every row as text, read the way the scripter reads it (the dialect's SELECT expression), so
    /// values the client can't hold exactly (Oracle's NUMBER(38), PostgreSQL's arrays) compare exactly.
    /// </summary>
    private static async Task<List<string>> SnapshotAsync(IDatabaseProvider provider, string cs, TableSchema schema, Case test)
    {
        var dialect = provider.ScriptDialect;
        var columns = schema.Columns.Where(c => !test.IgnoredColumns.Contains(c.Name, StringComparer.OrdinalIgnoreCase)).ToList();
        var key = schema.Columns.First(c => c.IsPrimaryKey);

        await using var cn = await provider.OpenConnectionAsync(cs);
        await using var cmd = cn.CreateCommand();
        cmd.CommandText = $"SELECT {string.Join(", ", columns.Select(dialect.SelectExpression))} " +
                          $"FROM {Qualify(provider, schema.Table)} ORDER BY {dialect.Quote(key.Name)}";

        var rows = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            rows.Add(string.Join(" | ", columns.Select((c, i) => $"{c.Name}={Text(r, i)}")));

        return rows;
    }

    private static string Text(DbDataReader r, int i)
    {
        if (r.IsDBNull(i))
            return "NULL";

        return r.GetValue(i) switch
        {
            byte[] bytes => "0x" + Convert.ToHexString(bytes),
            double d => d.ToString("R", CultureInfo.InvariantCulture),
            float f => f.ToString("R", CultureInfo.InvariantCulture),
            DateTime dt => dt.ToString("O", CultureInfo.InvariantCulture),
            DateTimeOffset dto => dto.ToString("O", CultureInfo.InvariantCulture),
            string s => s,
            IEnumerable items => "[" + string.Join(",", items.Cast<object>()) + "]",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            var other => other.ToString() ?? "",
        };
    }

    private static async Task RunAsync(IDatabaseProvider provider, string cs, TableScript script)
    {
        await using var cn = await provider.OpenConnectionAsync(cs);
        foreach (var statement in script.Statements)
        {
            await using var cmd = cn.CreateCommand();
            cmd.CommandText = statement.Sql;

            try
            {
                await cmd.ExecuteNonQueryAsync();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"{ex.Message}\n\nin:\n{statement.Sql}\n\nscript:\n{script.Text}", ex);
            }
        }
    }

    private static async Task ExecuteAsync(IDatabaseProvider provider, string cs, string sql)
    {
        await using var cn = await provider.OpenConnectionAsync(cs);
        await using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task TryExecuteAsync(IDatabaseProvider provider, string cs, string sql)
    {
        try
        {
            await ExecuteAsync(provider, cs, sql);
        }
        catch
        {
            // Cleanup only; the test has already said what went wrong.
        }
    }
}
