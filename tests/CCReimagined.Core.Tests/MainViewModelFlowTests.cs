using CCReimagined.App.ViewModels;
using CCReimagined.Core.Profiles;
using CCReimagined.Core.Providers;
using Microsoft.Data.Sqlite;

namespace CCReimagined.Core.Tests;

/// <summary>
/// Drives the view model through the same sequence the window does — pick an engine, connect,
/// pick a relation, choose the key and list parameters, generate — against a real SQLite file.
/// The view model holds no Avalonia types, so this runs headless.
/// </summary>
public sealed class MainViewModelFlowTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"ccr-vm-{Guid.NewGuid():N}.db");

    // Kept under temp so the suite never writes to the developer's real config directory.
    private readonly string _configRoot = Path.Combine(Path.GetTempPath(), $"ccr-vm-cfg-{Guid.NewGuid():N}");

    private ProfileStore TempStore() => new(Path.Combine(_configRoot, "connections.json"));

    public async Task InitializeAsync()
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
        }.ConnectionString;

        await using var cn = new SqliteConnection(cs);
        await cn.OpenAsync();
        await using var cmd = cn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE Member (
                MemberId    INTEGER PRIMARY KEY,
                LastName    VARCHAR(40) NOT NULL,
                ProgramCode VARCHAR(8)
            );

            CREATE TABLE Claim (
                ClaimId  INTEGER PRIMARY KEY,
                MemberId INTEGER NOT NULL,
                Amount   DECIMAL(10,2) NOT NULL
            );
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();

        if (File.Exists(_dbPath))
            File.Delete(_dbPath);

        if (Directory.Exists(_configRoot))
            Directory.Delete(_configRoot, recursive: true);

        return Task.CompletedTask;
    }

    private MainViewModel ConnectedToSqlite()
    {
        var vm = new MainViewModel(TempStore())
        {
            SelectedProvider = ProviderRegistry.ById("sqlite"),
        };

        vm.DatabaseOrPath = _dbPath;
        return vm;
    }

    [Fact]
    public async Task Choosing_sqlite_reshapes_the_connection_form()
    {
        var vm = ConnectedToSqlite();

        // SQLite has no host, no server-side database list and no integrated auth, and the
        // window binds each of those to the provider's capabilities rather than hard-coding them.
        Assert.False(vm.NeedsHost);
        Assert.False(vm.SupportsDatabaseEnumeration);
        Assert.False(vm.SupportsIntegratedAuth);
        Assert.True(vm.DatabaseIsFilePath);
        Assert.Equal("Database file", vm.DatabaseLabel);

        await Task.CompletedTask;
    }

    [Fact]
    public async Task Connect_lists_relations_without_a_database_picker()
    {
        var vm = ConnectedToSqlite();

        await vm.ConnectCommand.ExecuteAsync(null);

        Assert.True(vm.IsConnected);
        Assert.False(vm.StatusIsError);
        Assert.Equal(2, vm.Relations.Count);
        Assert.Contains(vm.Relations, r => r.Display == "Member");
        Assert.Contains(vm.Relations, r => r.Display == "Claim");
    }

    [Fact]
    public async Task Connecting_to_a_missing_file_reports_the_error_and_stays_disconnected()
    {
        var vm = new MainViewModel(TempStore())
        {
            SelectedProvider = ProviderRegistry.ById("sqlite"),
            DatabaseOrPath = Path.Combine(Path.GetTempPath(), "definitely-not-here.db"),
        };

        await vm.ConnectCommand.ExecuteAsync(null);

        Assert.False(vm.IsConnected);
        Assert.True(vm.StatusIsError);
        Assert.Empty(vm.Relations);
    }

    [Fact]
    public async Task Filtering_narrows_the_relation_list()
    {
        var vm = ConnectedToSqlite();
        await vm.ConnectCommand.ExecuteAsync(null);

        vm.RelationFilter = "clai";

        Assert.Single(vm.Relations);
        Assert.Equal("Claim", vm.Relations[0].Display);

        vm.RelationFilter = "";
        Assert.Equal(2, vm.Relations.Count);
    }

    [Fact]
    public async Task Selecting_a_relation_loads_columns_and_preselects_the_key()
    {
        var vm = ConnectedToSqlite();
        await vm.ConnectCommand.ExecuteAsync(null);

        vm.SelectedRelation = vm.Relations.First(r => r.Display == "Member");
        await vm.PendingWork;

        Assert.Equal(3, vm.Columns.Count);
        Assert.Equal("Member", vm.ClassName);

        var key = Assert.Single(vm.Columns, c => c.IsKey);
        Assert.Equal("MemberId", key.Name);
        Assert.Contains("database-generated", vm.SchemaSummary);
    }

    [Fact]
    public async Task Ticking_a_second_key_clears_the_first()
    {
        var vm = ConnectedToSqlite();
        await vm.ConnectCommand.ExecuteAsync(null);

        vm.SelectedRelation = vm.Relations.First(r => r.Display == "Member");
        await vm.PendingWork;

        vm.Columns.First(c => c.Name == "LastName").IsKey = true;

        // The grid's Key column behaves as a radio group, so exactly one stays ticked.
        var key = Assert.Single(vm.Columns, c => c.IsKey);
        Assert.Equal("LastName", key.Name);
    }

    [Fact]
    public async Task Generate_emits_a_class_keyed_and_parameterised_as_chosen()
    {
        var vm = ConnectedToSqlite();
        await vm.ConnectCommand.ExecuteAsync(null);

        vm.SelectedRelation = vm.Relations.First(r => r.Display == "Member");
        await vm.PendingWork;

        vm.TargetNamespace = "Contoso.Data";
        vm.ClassName = "Member";
        vm.Columns.First(c => c.Name == "ProgramCode").IsListParameter = true;

        vm.GenerateCommand.Execute(null);

        Assert.True(vm.HasOutput);
        Assert.Equal("Member.cs", vm.GeneratedFileName);
        Assert.Contains("namespace Contoso.Data;", vm.GeneratedCode);
        Assert.Contains("GetListByProgramCodeAsync", vm.GeneratedCode);
        Assert.Contains("SqliteConnection", vm.GeneratedCode);
        Assert.DoesNotContain("GetListByLastNameAsync", vm.GeneratedCode);

        var (assembly, errors) = GeneratedCodeCompiler.Compile(
            vm.GeneratedCode,
            "VmGeneratedMember",
            typeof(SqliteConnection));

        Assert.True(assembly is not null, string.Join("\n", errors));
    }

    [Fact]
    public async Task Retargeting_the_profile_emits_another_engines_client_from_the_same_schema()
    {
        var vm = ConnectedToSqlite();
        await vm.ConnectCommand.ExecuteAsync(null);

        vm.SelectedRelation = vm.Relations.First(r => r.Display == "Member");
        await vm.PendingWork;

        // Browsing SQLite but emitting Npgsql is the migration case the provider seam exists for.
        vm.SelectedCodegenProfile = ProviderRegistry.ById("postgresql").CodegenProfile;
        vm.GenerateCommand.Execute(null);

        Assert.Contains("NpgsqlConnection", vm.GeneratedCode);
        Assert.Contains("RETURNING", vm.GeneratedCode);
        Assert.DoesNotContain("SqliteConnection", vm.GeneratedCode);
    }

    [Fact]
    public async Task Generating_brings_the_output_tab_forward()
    {
        var vm = ConnectedToSqlite();
        await vm.ConnectCommand.ExecuteAsync(null);

        vm.SelectedRelation = vm.Relations.First(r => r.Display == "Member");
        await vm.PendingWork;

        // Picking a relation shows its columns...
        Assert.Equal(0, vm.SelectedTabIndex);

        vm.GenerateCommand.Execute(null);

        // ...and generating shows the result, rather than leaving it behind a tab.
        Assert.Equal(2, vm.SelectedTabIndex);
    }

    [Fact]
    public async Task Switching_provider_resets_the_browse_state()
    {
        var vm = ConnectedToSqlite();
        await vm.ConnectCommand.ExecuteAsync(null);

        vm.SelectedRelation = vm.Relations.First(r => r.Display == "Member");
        await vm.PendingWork;

        vm.SelectedProvider = ProviderRegistry.ById("sqlserver");

        // Relations and columns belonged to the old connection, so they must not linger.
        Assert.False(vm.IsConnected);
        Assert.Empty(vm.Relations);
        Assert.Empty(vm.Columns);
        Assert.Equal("1433", vm.Port);
        Assert.Equal("sqlserver", vm.SelectedCodegenProfile.Id);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var cn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _dbPath }.ConnectionString);
        await cn.OpenAsync();
        await using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Table_script_drops_re_creates_and_refills_the_selected_table()
    {
        await ExecuteAsync("INSERT INTO Member (LastName, ProgramCode) VALUES ('O''Brien', 'A1'), ('Zoë', NULL)");

        var vm = ConnectedToSqlite();
        await vm.ConnectCommand.ExecuteAsync(null);

        vm.SelectedRelation = vm.Relations.First(r => r.Display == "Member");
        await vm.PendingWork;
        Assert.True(vm.CanScriptTable);

        vm.IncludeRowInserts = true;
        await vm.GenerateTableScriptCommand.ExecuteAsync(null);

        Assert.False(vm.StatusIsError, vm.StatusMessage);
        Assert.True(vm.HasTableScript);
        Assert.Equal(3, vm.SelectedTabIndex);
        Assert.Equal("Member.recreate.sql", vm.TableScriptFileName);
        Assert.Contains("DROP TABLE IF EXISTS \"Member\";", vm.TableScript);
        Assert.Contains("CREATE TABLE Member (", vm.TableScript);
        Assert.Contains("VALUES (1, 'O''Brien', 'A1');", vm.TableScript);
        Assert.Contains("VALUES (2, 'Zoë', NULL);", vm.TableScript);
        Assert.Contains("2 row(s)", vm.StatusMessage);
        Assert.Equal(SyntaxColorizer.SyntaxLanguage.MsSql, vm.ScriptLanguage);
    }

    [Fact]
    public async Task A_long_table_script_is_coloured_quickly()
    {
        // SyntaxColorizer 1.0.2 tokenized in time quadratic in the text's length, on the UI thread:
        // 20,000 rows of INSERTs froze the window for minutes. 1.2.1 is linear; this script took about
        // 30 seconds on 1.0.2 and takes well under one on 1.2.1.
        await ExecuteAsync(
            "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 5000) " +
            "INSERT INTO Member (LastName, ProgramCode) SELECT 'Watson ' || i, 'A1' FROM n");

        var vm = ConnectedToSqlite();
        await vm.ConnectCommand.ExecuteAsync(null);
        vm.SelectedRelation = vm.Relations.First(r => r.Display == "Member");
        await vm.PendingWork;

        vm.IncludeRowInserts = true;
        await vm.GenerateTableScriptCommand.ExecuteAsync(null);

        Assert.False(vm.StatusIsError, vm.StatusMessage);
        Assert.Contains("5,000 row(s)", vm.StatusMessage);
        Assert.Equal(SyntaxColorizer.SyntaxLanguage.MsSql, vm.ScriptLanguage);

        var tokenizer = SyntaxColorizer.Tokenization.TokenizerFactory.GetTokenizer(vm.ScriptLanguage)!;
        tokenizer.Tokenize("SELECT 1;").Count(); // compile the patterns outside the timing

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var tokens = tokenizer.Tokenize(vm.TableScript).Count();
        watch.Stop();

        Assert.True(tokens > 50_000, $"{tokens} tokens");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"Tokenizing took {watch.Elapsed}");
    }

    [Fact]
    public async Task Table_script_without_rows_leaves_the_inserts_out()
    {
        await ExecuteAsync("INSERT INTO Member (LastName) VALUES ('Watson')");

        var vm = ConnectedToSqlite();
        await vm.ConnectCommand.ExecuteAsync(null);
        vm.SelectedRelation = vm.Relations.First(r => r.Display == "Member");
        await vm.PendingWork;

        await vm.GenerateTableScriptCommand.ExecuteAsync(null);

        Assert.Contains("CREATE TABLE Member (", vm.TableScript);
        Assert.DoesNotContain("INSERT INTO", vm.TableScript);
    }

    [Fact]
    public async Task Table_script_goes_when_another_table_is_selected()
    {
        var vm = ConnectedToSqlite();
        await vm.ConnectCommand.ExecuteAsync(null);
        vm.SelectedRelation = vm.Relations.First(r => r.Display == "Member");
        await vm.PendingWork;
        await vm.GenerateTableScriptCommand.ExecuteAsync(null);
        Assert.True(vm.HasTableScript);

        // A script that drops Member must never sit beside Claim's columns.
        vm.SelectedRelation = vm.Relations.First(r => r.Display == "Claim");
        await vm.PendingWork;

        Assert.False(vm.HasTableScript);
        Assert.Equal("", vm.TableScript);
    }

    [Fact]
    public async Task A_view_cannot_be_scripted()
    {
        await ExecuteAsync("CREATE VIEW MemberNames AS SELECT LastName FROM Member");

        var vm = ConnectedToSqlite();
        await vm.ConnectCommand.ExecuteAsync(null);
        vm.SelectedRelation = vm.Relations.First(r => r.Display == "MemberNames");
        await vm.PendingWork;

        Assert.False(vm.CanScriptTable);

        await vm.GenerateTableScriptCommand.ExecuteAsync(null);
        Assert.True(vm.StatusIsError);
        Assert.False(vm.HasTableScript);
    }

    [Fact]
    public async Task A_row_limit_that_is_not_a_number_is_refused()
    {
        var vm = ConnectedToSqlite();
        await vm.ConnectCommand.ExecuteAsync(null);
        vm.SelectedRelation = vm.Relations.First(r => r.Display == "Member");
        await vm.PendingWork;

        vm.IncludeRowInserts = true;
        vm.RowInsertLimit = "lots";
        await vm.GenerateTableScriptCommand.ExecuteAsync(null);

        Assert.True(vm.StatusIsError);
        Assert.False(vm.HasTableScript);
    }

    [Theory]
    [InlineData(null, "Orders", "Orders.recreate.sql")]
    [InlineData("dbo", "Orders", "dbo.Orders.recreate.sql")]
    [InlineData("sales", "a/b:c", "sales.a_b_c.recreate.sql")]
    public void Script_file_names_are_safe_to_save(string? schema, string name, string expected) =>
        Assert.Equal(expected, MainViewModel.ScriptFileName(new CCReimagined.Core.Model.TableRef(schema, name)));
}
