using System.Globalization;
using System.Text.RegularExpressions;
using CCReimagined.Core.Codegen;
using CCReimagined.Core.Model;

namespace CCReimagined.Core.Scripting;

/// <summary>
/// How one engine writes a script: quoting, DROP, statement endings, and above all how a value
/// read from a row becomes a literal that the same engine reads back unchanged. One per engine,
/// handed out by <see cref="Providers.IDatabaseProvider.ScriptDialect"/>.
/// </summary>
public abstract partial class SqlScriptDialect
{
    protected SqlScriptDialect(ICodegenProfile quoting) => Quoting = quoting;

    /// <summary>The engine's codegen profile, which already knows how it quotes names.</summary>
    protected ICodegenProfile Quoting { get; }

    protected static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public string Quote(string identifier) => Quoting.QuoteIdentifier(identifier);

    public string Qualify(TableRef table) => Quoting.QualifyRelation(table);

    /// <summary>A line on its own between batches (SQL Server's GO), or null.</summary>
    public virtual string? BatchSeparator => null;

    /// <summary>Client settings written at the top of the file, not executed as statements (Oracle's SET DEFINE OFF).</summary>
    public virtual IReadOnlyList<string> Prologue => [];

    /// <summary>Drops the table when it exists, and does nothing when it doesn't.</summary>
    public virtual SqlStatement DropTable(TableRef table) => new($"DROP TABLE IF EXISTS {Qualify(table)}");

    /// <summary>The statement as a script file holds it.</summary>
    public virtual string Terminate(SqlStatement statement) =>
        statement.IsBlock ? statement.Sql + "\n/" : statement.Sql + ";";

    /// <summary>What the row SELECT reads for a column; a cast where the reader can't hold the value exactly.</summary>
    public virtual string SelectExpression(ColumnInfo column) => Quote(column.Name);

    /// <summary>False for columns the engine computes, which won't take a value.</summary>
    public virtual bool CanInsert(ColumnInfo column) => !column.IsComputed;

    /// <summary>A value read from a row, written as a literal; NULL for a database null.</summary>
    public string Literal(object? value, ColumnInfo column, ScriptNotes notes) =>
        value is null or DBNull ? "NULL" : FormatLiteral(value, column, notes);

    protected abstract string FormatLiteral(object value, ColumnInfo column, ScriptNotes notes);

    /// <summary>A comment holding <paramref name="text"/>, one "--" line per line of it.</summary>
    public static string Comment(string text) =>
        string.Join("\n", text.Replace("\r", "").Split('\n').Select(line => line.Length == 0 ? "--" : "-- " + line));

    // ------------------------------------------------------------------ helpers for the engines

    /// <summary>'text' with each quote doubled, after an optional prefix such as N.</summary>
    protected static string Quoted(string text, string prefix = "") => prefix + "'" + text.Replace("'", "''") + "'";

    protected static string Hex(byte[] bytes) => Convert.ToHexString(bytes);

    /// <summary>
    /// A double that reads back as the same double ("R" round-trips), always with a decimal point
    /// or exponent, so an engine that types literals (SQLite) keeps it a real number.
    /// </summary>
    protected static string Real(double value)
    {
        var text = value.ToString("R", Invariant);
        return text.Contains('.') || text.Contains('E') ? text : text + ".0";
    }

    /// <summary>Integers, decimals and the other formattable numbers, in invariant culture.</summary>
    protected static string? Integral(object value) => value switch
    {
        bool => null,
        sbyte or byte or short or ushort or int or uint or long or ulong or decimal
            => ((IFormattable)value).ToString(null, Invariant),
        System.Numerics.BigInteger big => big.ToString(Invariant),
        _ => null,
    };

    /// <summary>True when <paramref name="text"/> is a plain SQL number (sign, digits, point, exponent).</summary>
    protected static bool IsPlainNumber(string text) => PlainNumber().IsMatch(text);

    [GeneratedRegex(@"^[+-]?(\d+(\.\d*)?|\.\d+)([eE][+-]?\d+)?$")]
    private static partial Regex PlainNumber();

    /// <summary>The engine's own type name, lower case, for decisions that depend on it.</summary>
    protected static string Native(ColumnInfo column) => column.NativeTypeName.Trim().ToLowerInvariant();

    /// <summary>A value of a type this dialect doesn't know, written as text and noted.</summary>
    protected static string Fallback(object value, ColumnInfo column, ScriptNotes notes, string prefix = "")
    {
        notes.Add($"{column.Name} ({column.NativeTypeName}) was written as text ({value.GetType().Name}); check it reads back as intended.");
        return Quoted(Convert.ToString(value, Invariant) ?? "", prefix);
    }
}
