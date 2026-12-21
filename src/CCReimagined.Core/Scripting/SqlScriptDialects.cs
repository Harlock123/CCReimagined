using System.Text;
using CCReimagined.Core.Codegen;
using CCReimagined.Core.Model;

namespace CCReimagined.Core.Scripting;

/// <summary>
/// PostgreSQL reads every column as its own text form (<c>::text</c>) and writes it back as a
/// quoted literal, which PostgreSQL parses with the column's input function. That round-trips
/// everything exactly, arrays, ranges, enums, json and bytea included, with no per-type code.
/// Numbers and booleans are left unquoted only to read better.
/// </summary>
public sealed class PostgreSqlScriptDialect(ICodegenProfile quoting) : SqlScriptDialect(quoting)
{
    public override string SelectExpression(ColumnInfo column) => Quote(column.Name) + "::text";

    protected override string FormatLiteral(object value, ColumnInfo column, ScriptNotes notes)
    {
        if (value is not string text)
            return Integral(value) ?? Fallback(value, column, notes);

        if (column.ClrType == ClrTypeKind.Boolean && text is "true" or "false" or "t" or "f")
            return text[0] == 't' ? "TRUE" : "FALSE";

        if (column.ClrType.IsNumeric() && IsPlainNumber(text))
            return text;

        return Quoted(text);
    }
}

/// <summary>
/// SQL Server: N'' strings, 0x binary, ISO 8601 dates cut to what each date type accepts,
/// and GO between the drop, the create and the rows.
/// </summary>
public sealed class SqlServerScriptDialect(ICodegenProfile quoting) : SqlScriptDialect(quoting)
{
    public override string? BatchSeparator => "GO";

    /// <summary>rowversion is set by the engine on every write and can't be given a value.</summary>
    public override bool CanInsert(ColumnInfo column) =>
        base.CanInsert(column) && Native(column) is not ("timestamp" or "rowversion");

    protected override string FormatLiteral(object value, ColumnInfo column, ScriptNotes notes) => value switch
    {
        string s => Quoted(s, "N"),
        bool b => b ? "1" : "0",
        double d => Real(d),
        float f => Real(f),
        byte[] bytes => "0x" + Hex(bytes),
        Guid g => Quoted(g.ToString("D")),
        DateTime dt => Quoted(dt.ToString(Native(column) switch
        {
            "date" => "yyyy-MM-dd",
            "smalldatetime" => "yyyy-MM-ddTHH:mm:ss",
            "datetime" => "yyyy-MM-ddTHH:mm:ss.fff",
            _ => "yyyy-MM-ddTHH:mm:ss.fffffff",
        }, Invariant)),
        DateTimeOffset dto => Quoted(dto.ToString("yyyy-MM-ddTHH:mm:ss.fffffffzzz", Invariant)),
        TimeSpan ts => Quoted(ts.ToString(@"hh\:mm\:ss\.fffffff", Invariant)),
        DateOnly d => Quoted(d.ToString("yyyy-MM-dd", Invariant)),
        TimeOnly t => Quoted(t.ToString("HH:mm:ss.fffffff", Invariant)),
        _ => Integral(value) ?? Fallback(value, column, notes, "N"),
    };
}

/// <summary>
/// MySQL and MariaDB. A string holding a backslash or a control character is written as hex
/// (<c>_utf8mb4 X'..'</c>): whether a backslash escapes depends on the server's sql_mode
/// (NO_BACKSLASH_ESCAPES), and hex reads back the same either way.
/// </summary>
public sealed class MySqlScriptDialect(ICodegenProfile quoting) : SqlScriptDialect(quoting)
{
    protected override string FormatLiteral(object value, ColumnInfo column, ScriptNotes notes) => value switch
    {
        string s when s.Any(ch => ch == '\\' || char.IsControl(ch) && ch is not ('\n' or '\r' or '\t'))
            => "_utf8mb4 X'" + Hex(Encoding.UTF8.GetBytes(s)) + "'",
        string s => Quoted(s),
        bool b => b ? "1" : "0",
        double d => Real(d),
        float f => Real(f),
        byte[] bytes => "X'" + Hex(bytes) + "'",
        Guid g => Quoted(g.ToString("D")),
        DateTime dt => Quoted(dt.ToString(Native(column) == "date" ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss.ffffff", Invariant)),
        DateTimeOffset dto => Quoted(dto.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.ffffff", Invariant)),
        TimeSpan ts => Quoted(Time(ts)),
        DateOnly d => Quoted(d.ToString("yyyy-MM-dd", Invariant)),
        TimeOnly t => Quoted(t.ToString("HH:mm:ss.ffffff", Invariant)),
        _ => Integral(value) ?? Fallback(value, column, notes),
    };

    /// <summary>MySQL's TIME runs past 24 hours and below zero: [-]hhh:mm:ss.ffffff.</summary>
    private static string Time(TimeSpan ts)
    {
        var sign = ts < TimeSpan.Zero ? "-" : "";
        var abs = ts.Duration();
        return $"{sign}{(long)abs.TotalHours:00}:{abs.Minutes:00}:{abs.Seconds:00}.{abs.Ticks % TimeSpan.TicksPerSecond / 10:000000}";
    }
}

/// <summary>SQLite keeps what it's given, so values go back as the storage class they came out as.</summary>
public sealed class SqliteScriptDialect(ICodegenProfile quoting) : SqlScriptDialect(quoting)
{
    protected override string FormatLiteral(object value, ColumnInfo column, ScriptNotes notes) => value switch
    {
        string s => Quoted(s),
        double.NaN => "NULL",
        double d when double.IsPositiveInfinity(d) => "9e999",
        double d when double.IsNegativeInfinity(d) => "-9e999",
        double d => Real(d),
        byte[] bytes => "X'" + Hex(bytes) + "'",
        bool b => b ? "1" : "0",
        _ => Integral(value) ?? Fallback(value, column, notes),
    };
}

/// <summary>
/// Oracle. Numbers, dates, timestamps and intervals are read as text (TO_CHAR) because the
/// managed reader can't hold them all exactly (NUMBER beyond 28 digits, nine-digit fractions,
/// time zones), then written back through TO_DATE, TO_TIMESTAMP(_TZ) or an INTERVAL literal.
/// A literal is capped at 4000 bytes, so long text is joined from pieces (TO_CLOB for CLOBs);
/// a BLOB over 2000 bytes can't be written as a literal at all and is left NULL, with a note.
/// </summary>
public sealed class OracleScriptDialect(ICodegenProfile quoting) : SqlScriptDialect(quoting)
{
    private const string DateFormat = "YYYY-MM-DD HH24:MI:SS";
    private const string TimestampFormat = "YYYY-MM-DD HH24:MI:SS.FF9";
    private const string TimestampTzFormat = "YYYY-MM-DD HH24:MI:SS.FF9 TZH:TZM";

    /// <summary>Pieces of 1000 characters stay under the 4000-byte limit even at four bytes each.</summary>
    private const int Piece = 1000;

    private const int MaxRawBytes = 2000;

    /// <summary>A "&amp;" in the data would otherwise make SQL*Plus and SQL Developer prompt for a substitution.</summary>
    public override IReadOnlyList<string> Prologue => ["SET DEFINE OFF"];

    public override SqlStatement DropTable(TableRef table)
    {
        var drop = $"DROP TABLE {Qualify(table)}".Replace("'", "''");
        return new SqlStatement($"""
            BEGIN
                EXECUTE IMMEDIATE '{drop}';
            EXCEPTION
                WHEN OTHERS THEN
                    IF SQLCODE != -942 THEN
                        RAISE;
                    END IF;
            END;
            """, IsBlock: true);
    }

    public override string SelectExpression(ColumnInfo column)
    {
        var name = Quote(column.Name);
        var type = Native(column);

        return type switch
        {
            "number" or "float" or "integer" => $"TO_CHAR({name}, 'TM9')",
            "date" => $"TO_CHAR({name}, '{DateFormat}')",
            _ when type.StartsWith("timestamp") && type.Contains("time zone")
                => $"TO_CHAR(CAST({name} AS TIMESTAMP WITH TIME ZONE), '{TimestampTzFormat}')",
            _ when type.StartsWith("timestamp") => $"TO_CHAR({name}, '{TimestampFormat}')",
            _ when type.StartsWith("interval") => $"TO_CHAR({name})",
            _ => name,
        };
    }

    protected override string FormatLiteral(object value, ColumnInfo column, ScriptNotes notes)
    {
        var type = Native(column);

        switch (value)
        {
            case string s when type is "number" or "float" or "integer":
                return IsPlainNumber(s) ? s : Quoted(s);
            case string s when type == "date":
                return $"TO_DATE({Quoted(s)}, '{DateFormat}')";
            case string s when type.StartsWith("timestamp") && type.Contains("time zone"):
                return $"TO_TIMESTAMP_TZ({Quoted(s)}, '{TimestampTzFormat}')";
            case string s when type.StartsWith("timestamp"):
                return $"TO_TIMESTAMP({Quoted(s)}, '{TimestampFormat}')";
            case string s when type.StartsWith("interval year"):
                return $"INTERVAL {Quoted(s)} YEAR(9) TO MONTH";
            case string s when type.StartsWith("interval day"):
                return $"INTERVAL {Quoted(s)} DAY(9) TO SECOND(9)";
            case string s:
                return Text(s, type);
            case double d:
                return Binary(d, "BINARY_DOUBLE");
            case float f:
                return Binary(f, "BINARY_FLOAT");
            case byte[] bytes when bytes.Length <= MaxRawBytes:
                return $"HEXTORAW('{Hex(bytes)}')";
            case byte[] bytes:
                notes.Add($"{column.Name}: values over {MaxRawBytes:N0} bytes can't be written as an Oracle literal and were left NULL ({bytes.Length:N0} bytes in one row).");
                return "NULL";
            case DateTime dt:
                return $"TO_TIMESTAMP('{dt.ToString("yyyy-MM-dd HH:mm:ss.fffffff", Invariant)}', '{TimestampFormat}')";
            case TimeSpan ts:
                return $"INTERVAL '{ts.Days} {ts.ToString(@"hh\:mm\:ss\.fffffff", Invariant)}' DAY(9) TO SECOND(9)";
            case bool b:
                return b ? "1" : "0";
            default:
                return Integral(value) ?? Fallback(value, column, notes);
        }
    }

    /// <summary>Text in pieces joined with ||: TO_CLOB pieces for a CLOB, which may run past 4000 bytes.</summary>
    private static string Text(string text, string type)
    {
        var national = type is "nvarchar2" or "nchar" or "nclob";
        var clob = type is "clob" or "nclob";
        var prefix = national ? "N" : "";

        if (text.Length <= Piece && !clob)
            return Quoted(text, prefix);

        var pieces = new List<string>();
        for (var i = 0; i < text.Length; i += Piece)
        {
            // Don't split a surrogate pair across two literals.
            var length = Math.Min(Piece, text.Length - i);
            if (i + length < text.Length && char.IsHighSurrogate(text[i + length - 1]))
                length--;

            var piece = Quoted(text.Substring(i, length), prefix);
            pieces.Add(clob ? $"{(national ? "TO_NCLOB" : "TO_CLOB")}({piece})" : piece);
            i -= Piece - length;
        }

        return pieces.Count == 0 ? (clob ? "EMPTY_CLOB()" : "''") : string.Join(" || ", pieces);
    }

    private static string Binary(double value, string type) => value switch
    {
        double.NaN => $"{type}_NAN",
        double.PositiveInfinity => $"{type}_INFINITY",
        double.NegativeInfinity => $"-{type}_INFINITY",
        _ => Real(value),
    };
}
