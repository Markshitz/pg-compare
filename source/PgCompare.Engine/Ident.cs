namespace PgCompare.Engine;

public static class Ident
{
    public static string Quote(string identifier)
    {
        if (string.IsNullOrEmpty(identifier)) throw new ArgumentException("Identifier is required.");
        if (identifier.IndexOf('\0') >= 0) throw new ArgumentException("Identifier contains a null character.");
        return "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    public static string Qualify(string schema, string name) => Quote(schema) + "." + Quote(name);

    /// <summary>
    /// Textual schema rewrite used when a mapping renames a schema.
    /// This is not a SQL parser. Callers must not treat a rewritten match as
    /// semantic proof if the schema name can also appear inside an expression.
    /// </summary>
    public static string RewriteSchema(string definition, string fromSchema, string toSchema)
    {
        if (string.IsNullOrEmpty(definition) || fromSchema == toSchema) return definition;
        var rewritten = definition.Replace(Quote(fromSchema) + ".", Quote(toSchema) + ".", StringComparison.Ordinal);
        rewritten = rewritten.Replace(fromSchema + ".", toSchema + ".", StringComparison.Ordinal);
        return rewritten;
    }
}

public static class SqlText
{
    public static string Normalize(string? sql)
    {
        if (string.IsNullOrEmpty(sql)) return "";
        var unified = sql.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = unified.Split('\n').Select(line => line.TrimEnd());
        return string.Join('\n', lines).Trim();
    }

    public static string QuoteLiteral(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
}
