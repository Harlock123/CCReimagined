# CCReimagined

[![build](https://github.com/Harlock123/CCReimagined/actions/workflows/build.yml/badge.svg)](https://github.com/Harlock123/CCReimagined/actions/workflows/build.yml)

A cross-platform rebuild of [CodeComplete](https://github.com/Harlock123/codecomplete) — the
WinForms tool that pointed at a SQL Server table and wrote a full data-abstraction class for it.

Two things change here. It runs natively on macOS, Windows and Linux via Avalonia, and it is no
longer tied to one database engine: discovery and code generation both go through provider
interfaces, so the tool can browse PostgreSQL and the class it writes can use Npgsql.

It focuses on the database orchestration — connect, browse, read schema, generate the data class —
and, since 1.2, writes a [drop and re-create script](#drop-and-re-create-scripts) for a table, with
an INSERT for every row if you want the data back too. The original tool's other generators (XAML, WinForms, HTML/CSS, TypeScript, the LM
Studio integration, the subnet scanner) are deliberately not carried over yet.

## Download

**[Get the latest release](../../releases/latest)**: the archive for your platform, then extract it and
run `CCReimagined.App`. Each build is one self-contained file, so there is no .NET to install first.

| Platform | Archive |
| --- | --- |
| Windows | `win-x64` or `win-arm64` (.zip) |
| macOS | `osx-arm64` for Apple Silicon, `osx-x64` for Intel (.tar.gz) |
| Linux | `linux-x64` or `linux-arm64` (.tar.gz) |

On macOS the archive holds `CCReimagined.app`, with its icon; drag it to Applications if you like.
It is signed ad hoc but not with an Apple developer ID or notarised, so the first time macOS won't
open it: choose **Done**, then **Open Anyway** under System Settings → Privacy & Security. If macOS
says instead that it "is damaged", clear the download mark once:
`xattr -dr com.apple.quarantine CCReimagined.app`.

On Linux, `chmod +x CCReimagined.App` if your extractor dropped the executable bit. To put it in
the app launcher with its icon, run `./CCReimagined.App install-desktop` once (it writes
`~/.local/share/applications/ccreimagined.desktop` and the icon beside it, no root needed;
`uninstall-desktop` takes them away). `CCReimagined.App --version` prints the version.

## Engines

| Engine | Browsing | Generated code uses |
| --- | --- | --- |
| Microsoft SQL Server | `sys.objects`, `sys.columns` | `Microsoft.Data.SqlClient` |
| PostgreSQL | `information_schema`, `pg_database` | `Npgsql` |
| MySQL / MariaDB | `information_schema` | `MySqlConnector` |
| SQLite | `sqlite_master`, `PRAGMA table_xinfo` | `Microsoft.Data.Sqlite` |
| Oracle | `all_tab_cols`, `all_tab_identity_cols` | `Oracle.ManagedDataAccess.Core` |

The engine you browse and the engine the generated class targets are separate choices. Browse a
SQL Server database, pick "PostgreSQL (Npgsql)" on the **Generate** tab, and you get a class that
talks to Postgres from the SQL Server schema — which is what porting a table between engines needs.

## What it looks like

![Connected to Oracle](docs/images/oracle-connected.png)

*Connected to Oracle Database 26ai. The left rail says **Schemas** rather than Databases,
because that is what Oracle lists — see [Oracle](#oracle) below. Nothing is auto-selected, and
the relations are schema-qualified.*

![The discovered schema](docs/images/oracle-schema.png)

*The discovered schema for `CCR.MEMBER`. The **C# type** column is the provider's mapping of
Oracle's types: `NUMBER(1)` to `bool`, `NUMBER(9)` to `int`, `NUMBER(12,2)` to `decimal`,
`TIMESTAMP WITH TIME ZONE` to `DateTimeOffset`, `CLOB` to `string`, `RAW` to `byte[]`. The
**Key** and **List param** ticks are the two choices you make before generating.*

![A read-only view](docs/images/oracle-readonly-view.png)

*An aggregating view. Oracle reports it as not updatable, so the summary says so and the
generated class comes out without `Add`, `Update` and `Delete` — see [Views](#views).*

![The generated class](docs/images/oracle-code.png)

*512 lines for Oracle. The header records the source relation, the target provider and the
NuGet package the file needs, so a generated class turns up in a review explaining itself.*

## Layout

```
src/CCReimagined.Core      provider-neutral model, schema discovery, code generation
  Model/                   ColumnInfo, TableSchema, ClrTypeKind, ConnectionSettings
  Providers/               IDatabaseProvider + one implementation per engine
  Codegen/                 ICodegenProfile + one profile per engine, SqlBuilder, the generator
  Scripting/               SqlScriptDialect per engine, TableScripter (drop and re-create scripts)
  Desktop/                 the Linux desktop entry behind install-desktop
src/CCReimagined.App       Avalonia UI (MVVM, CommunityToolkit.Mvvm, SyntaxColorizer)
  Assets/                  AppIcon.svg and make-icons.sh, which renders the .ico, .png and .icns
packaging/macos/           Info.plist for CCReimagined.app
tests/CCReimagined.Core.Tests
```

The two seams that matter:

- **`IDatabaseProvider`** — everything needed to explore an engine at design time: build a
  connection string, list databases, list tables and views, read a table's columns. Each provider
  maps its native type names onto the neutral `ClrTypeKind` once, during discovery.
- **`ICodegenProfile`** — everything that differs in the *emitted* code: the ADO.NET type names,
  the parameter sigil, the DbType enum, identifier quoting, and how a generated key comes back
  after an INSERT. The generator is written once against this interface.

Adding an engine means writing one of each. No change to the generator, and no change to the UI —
Oracle was added that way, the only generator change being a third identity strategy, because
Oracle returns a generated key through an output bind variable rather than a result set.

## What it generates

Given a table and the choices you make in the grid, you get one `partial` class with:

- A property per column, typed from the database (`int`, `string?`, `DateOnly?`, `byte[]`…), with
  optional truncating setters for length-bounded text.
- `Initialize()` and `CopyFields(DbDataReader)`.
- `ReadAsync` / `AddAsync` / `UpdateAsync` / `DeleteAsync` / `RecExistsAsync` / `ReadAsDataTableAsync`,
  each with an optional blocking wrapper.
- `GetAllAsync`, plus a `GetListBy<Column>Async` for every column you tick as a **list param** —
  the modern form of the original tool's "what field to use for the list getters" prompt.

The SQL lives in `const` raw string literals at the top of the class, so it is reviewable rather
than assembled at runtime.

### Differences from the original generated classes

The shape is deliberately familiar, but some behaviours were fixed rather than carried forward:

- **Nullable columns become nullable properties.** The old classes used sentinels (`""`, `DateTime`
  min), so "not set" and "legitimately empty" were indistinguishable. Binding an empty string as
  NULL is still available as an opt-in on the **Generate** tab.
- **Reserved-word handling is an exact match.** The original tested whether a column name *contained*
  a keyword, so `INTERVIEWER` was renamed because it contains `int`.
- **Columns are ordered as the table declares them**, not alphabetically.
- **Identity detection covers more than `IDENTITY`** — serial defaults, `AUTO_INCREMENT`, and
  SQLite's `INTEGER PRIMARY KEY` rowid alias, which only auto-numbers on a rowid table.
- **A table with no auto-numbering key still generates.** The old tool showed a modal warning and
  assumed the first column; here the assumption is shown in the summary line and the key is a
  checkbox you can move.
- **`ReadAsDataSet` became `ReadAsDataTableAsync`**, built on `DataTable.Load` over a reader, because
  not every provider ships a `DataAdapter`.
- **Parameters carry their declared size** for bounded text and binary columns, so the server reuses
  one cached plan instead of one per value length.
- **A read-only view generates a read-only class.** The original emitted `Add`, `Update` and
  `Delete` for any view and left you to find out at runtime.

### Views

A class generated from a view only gets `Add`, `Update` and `Delete` when the database allows
writes through it. The engines differ in how they answer, and one of them answers wrongly, so
each is asked in the way that is actually reliable:

| Engine | How it is determined |
| --- | --- |
| PostgreSQL | `information_schema.views.is_updatable`, plus `is_trigger_updatable` for an INSTEAD OF trigger |
| MySQL / MariaDB | `information_schema.views.is_updatable` |
| SQLite | Read-only unless an INSTEAD OF trigger exists — SQLite refuses writes through a view outright |
| Oracle | `all_updatable_columns`, which is per column and reliable |
| SQL Server | `IS_UPDATABLE` exists but reports `NO` for views that accept an `UPDATE`, so it is not read. An INSTEAD OF trigger proves updatability; otherwise the answer is *unknown* |

Unknown is treated generously: the mutating methods are still generated, and the uncertainty is
recorded in the warnings rather than capability being removed silently. The **Generate** tab has a
three-state tick to overrule the database in either direction.

## Drop and re-create scripts

The **Table script** tab writes SQL that drops the selected table and creates it again exactly as
it is now, in that engine's own dialect and syntax-highlighted. Tick **Include an INSERT for every
row** and the script puts the data back too, keys included. **Row limit** scripts only the first
rows by primary key (blank means every row). **Copy** and **Save as…** (a `.sql` file) take it
from there; it is also under **Database › Script drop and re-create**.

![A drop and re-create script](docs/images/table-script.png)

What the script re-creates, per engine:

| Engine | The definition comes from | Around the rows |
| --- | --- | --- |
| PostgreSQL | `pg_catalog`: columns, defaults, constraints, indexes, comments, owned `serial` sequences | `OVERRIDING SYSTEM VALUE` for `ALWAYS` identities, then `setval` so the sequence carries on after the highest key |
| SQL Server | the `sys` views: collations, computed, sparse and temporal columns, constraints by name, filtered and included-column indexes | `SET IDENTITY_INSERT ON/OFF`; `GO` after each section |
| MySQL / MariaDB | `SHOW CREATE TABLE` | `AUTO_INCREMENT` carries on by itself |
| Oracle | `DBMS_METADATA.GET_DDL`, plus indexes and comments | an `ALWAYS` identity is switched to `BY DEFAULT` for the rows, then restarted after the highest key; `SET DEFINE OFF` first |
| SQLite | the table's own `CREATE` text, its indexes and triggers | the rowid alias takes the scripted keys |

Values are written so they read back identically: text with quotes, line breaks and characters
beyond Latin-1, exact decimals and doubles, dates and times to the full precision the column
holds, binary as hex. Computed and `rowversion` columns are left out of the INSERTs, because the
database fills them in. The header says what the script will do and anything it could not
include (triggers on SQL Server and MySQL, grants, a value it could not read), so the caveats
travel with the file.

The script drops before it creates, so it is meant for one table at a time: a table that another
table's foreign key points to can't be dropped until that key is, and the header says so. A view
can't be scripted this way; the button is off while one is selected.

## Oracle

Oracle is the only engine here where the connection fields do not mean what they do elsewhere,
so it is worth reading once.

**The Database field is a service name, not a schema.** On Oracle Database Free that is
`FREEPDB1`. Get it wrong and you get ORA-50201, whose message — *"failed to connect to server or
failed to parse connect string"* — blames the syntax of a connect string that is perfectly
well-formed:

```
DATA SOURCE=localhost:1521/FREEPDB1   connects
DATA SOURCE=localhost:1521/CCR        ORA-50201, because CCR is the schema
```

The tool adds its own explanation to that error rather than passing Oracle's wording along
unhelped.

**The left rail lists schemas, not databases.** Selecting one filters the relation list; it does
not reconnect, because a schema is part of an object's name rather than somewhere to connect to.
Nothing is selected for you, since the connected service is never one of the entries.

**A generated key comes back through an output parameter.** Oracle has no `SCOPE_IDENTITY` and
no `RETURNING` clause that yields a result set, so `AddAsync` binds an output parameter and reads
it after the insert:

```sql
INSERT INTO "CCR"."MEMBER" ( ... ) VALUES ( :p_last_name, ... )
RETURNING "MEMBER_ID" INTO :p_generated_key
```

**Identifiers fold to upper case unless they were quoted.** A table created as `member` is
stored as `MEMBER`, and the generated properties follow the catalog. The tool resolves whichever
spelling the catalog actually holds, preferring an exact match so a quoted mixed-case name is
never confused with a differently-cased sibling.

**There is one numeric type.** `NUMBER(1)` is the conventional boolean, `NUMBER(p,0)` is an
integer whose width depends on `p`, and an unconstrained `NUMBER` exceeds every fixed CLR type,
so it maps to `decimal`.

| Oracle | C# |
| --- | --- |
| `NUMBER(1)` | `bool` |
| `NUMBER(2..4,0)` | `short` |
| `NUMBER(5..9,0)` | `int` |
| `NUMBER(10..18,0)` | `long` |
| `NUMBER`, `NUMBER(p,s)` | `decimal` |
| `VARCHAR2`, `NVARCHAR2`, `CHAR`, `CLOB`, `NCLOB` | `string` |
| `DATE`, `TIMESTAMP` | `DateTime` |
| `TIMESTAMP WITH TIME ZONE` | `DateTimeOffset` |
| `INTERVAL DAY TO SECOND` | `TimeSpan` |
| `BLOB`, `RAW` | `byte[]` |
| `BINARY_FLOAT` / `BINARY_DOUBLE` | `float` / `double` |

To try it against the sample database:

```
cd dev/sample-databases
docker compose --profile oracle up -d
./seed-oracle.sh
```

Then connect with server `localhost`, port `1521`, database `FREEPDB1`, user `ccr`, password
`ccr_dev_password`, and **Integrated security unticked**.

## Saved connections

The **Profile** row at the top of the window saves the connection fields under a name. Type a new
name in *Save as* and press **Save** to create one; keep the name to overwrite. The profile you
last connected with is restored on the next launch, along with the editor theme.

Profiles live in a JSON file under the platform config directory — `~/.config/CCReimagined` on
Linux, `~/Library/Application Support/CCReimagined` on macOS, `%APPDATA%\CCReimagined` on Windows.
The path is shown on the **Connection** tab.

**Passwords are never written to disk.** A profile keeps the host, port, database, user name and
options; you supply the password on connect. This also holds for a saved raw connection string:
every password-bearing keyword (`Password`, `Pwd`, `Client Secret`, and friends) is stripped before
the profile is persisted, so pasting a full connection string cannot leak a secret into the file.
The file is written `0600` on Unix anyway, since it still maps out which servers you reach.

## Running it

```
dotnet run --project src/CCReimagined.App
dotnet test
```

Requires the .NET 10 SDK.

### Builds

Every push to `main` runs the suite and publishes all six targets; a `v*` tag does the same and
attaches them to a GitHub release. Linux and Windows are cross-published from one Linux runner;
macOS is built on a macos-15 runner, where `CCReimagined.app` can be signed and started.

The program has its own icon: in the Windows `.exe`, in the window, in the macOS bundle and in the
Linux desktop entry. All of them come from `src/CCReimagined.App/Assets/AppIcon.svg` (and
`AppIcon-small.svg` for 24 px and under); after changing either, run `Assets/make-icons.sh`
(needs `rsvg-convert` and ImageMagick) and commit what it writes.

```
./build.sh                              # all six targets, one self-contained file each
./build.sh --targets "win-x64 osx-arm64"
./build.sh --mode aot                   # native, this machine's OS only
```

macOS targets come out as `CCReimagined.app` inside the archive. On a Mac, `build.sh` signs the
bundle ad hoc, which Apple silicon needs before it will start a program; built anywhere else it
is left unsigned, so build macOS releases on a Mac.

| | x64 | arm64 |
| --- | --- | --- |
| Linux | `linux-x64` | `linux-arm64` |
| Windows | `win-x64` | `win-arm64` |
| macOS | `osx-x64` | `osx-arm64` |

The default publish is self-contained and single-file — one executable per target with the .NET
runtime and Avalonia's native libraries inside it, so there is nothing to install alongside it.
Ahead-of-time compilation is available with `--mode aot`: faster to start and smaller, but it is
**not** a single file (`libSkiaSharp` and `libHarfBuzzSharp` must stay beside the executable) and
it cannot cross operating systems, so CI treats it as an opt-in extra rather than what ships.

### A note on the Avalonia version

The app is pinned to **Avalonia 11.3** rather than 12, because the generated-code editor uses
[SyntaxColorizer](https://github.com/Harlock123/SyntaxColorizer), whose package (1.2.1, kept in
`packages/local` rather than fetched from nuget.org) is built against Avalonia 11. The library's source retargets to Avalonia 12 + AvaloniaEdit 12
without a single code change, so moving this app to 12 is a matter of publishing a v12 build of
that package first. `Avalonia.Controls.DataGrid` tops out at 11.3.13 on the 11.x line while the
rest sit at 11.3.22 — that combination is deliberate, since 11.3.22 pulls a patched
`Tmds.DBus.Protocol` and still satisfies the DataGrid's dependency.

### Getting out

The window carries its own menu, because a titlebar close button is not something every desktop
provides — a tiling window manager draws none, and relies on its own keybinding instead.

| | |
| --- | --- |
| **File > Exit** | Windows and Linux, in the window's menu bar |
| **CCReimagined > Quit** | macOS, in the system menu bar |
| `Ctrl+Q` | Windows and Linux |
| `Cmd+Q` | macOS |
| `Ctrl+S` | Save the generated class |

On Linux the app currently runs through XWayland rather than natively on Wayland. It works, but it
is worth revisiting if Avalonia's Wayland backend matures.

## Tests

Tests never touch your real config directory — every view model in the suite is handed a profile
store under a temp path.

The suite creates a real SQLite database, discovers it through the provider, generates a class,
**compiles that class with Roslyn**, and drives CRUD through it by reflection — so a generation
change that produces code which does not build, or does not round-trip a row, fails the build.
The view-model tests run the same connect → browse → select → generate sequence the window does.

### Live-server tests

Each engine emits a different class — a different ADO.NET client, a different DbType enum, and
above all a different way of handing back a generated key (PostgreSQL returns it from the INSERT,
MySQL fetches it with `LAST_INSERT_ID`). `LiveCrudTests` compiles the generated class and runs
insert, key read-back, read, update, exists, list getters and delete against a real server, for
PostgreSQL, MySQL, MariaDB and SQL Server.

They need the sample servers from `dev/sample-databases`. When a server is not reachable the
tests **skip** rather than fail, so a bare checkout with nothing running still goes green:

```
docker compose -f dev/sample-databases/docker-compose.yml up -d
dotnet test
```

Point them elsewhere with a full connection string per engine:

```
CCR_TEST_POSTGRES=... CCR_TEST_MYSQL=... CCR_TEST_MARIADB=... CCR_TEST_SQLSERVER=... dotnet test
```

The SQL Server target creates its test database if it is missing, so it needs a reachable server
and nothing else. On arm64 that means the `mssql-arm` profile — see
`dev/sample-databases/README.md` for why the real amd64 image will not run there.
