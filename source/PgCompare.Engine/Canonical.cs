namespace PgCompare.Engine;

public enum SortKind
{
    Unsupported,
    Int64,
    Decimal,
    Text,
    Bytes,
    Bool,
    Date,
    Timestamp,
    Timestamptz,
    Float,
}

public static class Canonical
{
    private static readonly HashSet<string> Scalar = new(StringComparer.Ordinal)
    {
        "bool", "int2", "int4", "int8", "numeric", "text", "varchar", "bpchar", "name",
        "uuid", "date", "time", "timetz", "timestamp", "timestamptz", "json", "jsonb",
        "float4", "float8", "bytea",
    };

    /// <summary>
    /// Values larger than this many bytes are compared by SHA-256 digest. That keeps one row below
    /// PostgreSQL's 1 GB message limit (error 54000) and keeps huge values out of client memory.
    /// </summary>
    public const int InlineLimit = 65536;
    public const string DigestPrefix = "pgcmp-sha256:";

    private static string TextExpression(string quoted, bool mayBeLarge) => mayBeLarge
        ? $"CASE WHEN {quoted} IS NULL THEN NULL WHEN octet_length({quoted}::text) > {InlineLimit} THEN '{DigestPrefix}' || encode(sha256(convert_to({quoted}::text, 'UTF8')), 'hex') ELSE {quoted}::text END"
        : $"CASE WHEN {quoted} IS NULL THEN NULL ELSE {quoted}::text END";

    public static bool TryExpression(ColumnInfo column, out string expression, out string reason)
    {
        var quoted = Ident.Quote(column.Name);
        if (column.TypeType == 'e')
        {
            expression = $"CASE WHEN {quoted} IS NULL THEN NULL ELSE {quoted}::text END";
            reason = "";
            return true;
        }
        if (column.TypeCategory == "A")
        {
            if (column.ElementTypeName is not null && Scalar.Contains(column.ElementTypeName) && column.ElementTypeName is not "float4" and not "float8" and not "bytea")
            {
                expression = TextExpression(quoted, true);
                reason = "";
                return true;
            }
            expression = "";
            reason = $"Array type {column.FormattedType} is not supported for exact comparison.";
            return false;
        }
        switch (column.TypeName)
        {
            case "float4":
                expression = FloatExpression(quoted, "float4");
                reason = "";
                return true;
            case "float8":
                expression = FloatExpression(quoted, "float8");
                reason = "";
                return true;
            case "bytea":
                expression = $"CASE WHEN {quoted} IS NULL THEN NULL WHEN octet_length({quoted}) > {InlineLimit} THEN '{DigestPrefix}' || encode(sha256({quoted}), 'hex') ELSE encode({quoted}, 'hex') END";
                reason = "";
                return true;
            default:
                if (Scalar.Contains(column.TypeName))
                {
                    expression = TextExpression(quoted, column.TypeName is "text" or "varchar" or "bpchar" or "json" or "jsonb");
                    reason = "";
                    return true;
                }
                expression = "";
                reason = $"Column type {column.FormattedType} is not supported for exact comparison.";
                return false;
        }
    }

    public static bool TrySort(ColumnInfo column, out SortKind kind, out string selectExpression, out string orderExpression)
    {
        var quoted = Ident.Quote(column.Name);
        orderExpression = quoted;
        switch (column.TypeName)
        {
            case "int2":
            case "int4":
            case "int8":
                kind = SortKind.Int64;
                selectExpression = $"{quoted}::bigint";
                return true;
            case "numeric":
                kind = SortKind.Decimal;
                selectExpression = quoted;
                return true;
            case "text":
            case "varchar":
            case "bpchar":
            case "name":
                kind = SortKind.Text;
                selectExpression = quoted;
                orderExpression = $"{quoted} COLLATE \"C\"";
                return true;
            case "uuid":
                kind = SortKind.Bytes;
                selectExpression = $"uuid_send({quoted})";
                return true;
            case "bytea":
                kind = SortKind.Bytes;
                selectExpression = quoted;
                return true;
            case "bool":
                kind = SortKind.Bool;
                selectExpression = quoted;
                return true;
            case "date":
                kind = SortKind.Date;
                selectExpression = quoted;
                return true;
            case "timestamp":
                kind = SortKind.Timestamp;
                selectExpression = quoted;
                return true;
            case "timestamptz":
                kind = SortKind.Timestamptz;
                selectExpression = quoted;
                return true;
            case "float4":
            case "float8":
                kind = SortKind.Float;
                selectExpression = $"{quoted}::float8";
                return true;
            default:
                kind = SortKind.Unsupported;
                selectExpression = "";
                return false;
        }
    }

    public static int Compare(object? left, object? right, SortKind kind)
    {
        if (left is null || right is null)
        {
            if (left is null && right is null) return 0;
            return left is null ? 1 : -1;
        }
        return kind switch
        {
            SortKind.Int64 => Convert.ToInt64(left).CompareTo(Convert.ToInt64(right)),
            SortKind.Decimal => Convert.ToDecimal(left).CompareTo(Convert.ToDecimal(right)),
            SortKind.Text => CompareCodePoints(Convert.ToString(left) ?? "", Convert.ToString(right) ?? ""),
            SortKind.Bytes => CompareBytes((byte[])left, (byte[])right),
            SortKind.Bool => (Convert.ToBoolean(left) ? 1 : 0).CompareTo(Convert.ToBoolean(right) ? 1 : 0),
            SortKind.Date => Comparer<DateOnly>.Default.Compare(AsDate(left), AsDate(right)),
            SortKind.Timestamp => DateTime.SpecifyKind(Convert.ToDateTime(left), DateTimeKind.Unspecified)
                .CompareTo(DateTime.SpecifyKind(Convert.ToDateTime(right), DateTimeKind.Unspecified)),
            SortKind.Timestamptz => AsOffset(left).CompareTo(AsOffset(right)),
            SortKind.Float => CompareFloat(Convert.ToDouble(left), Convert.ToDouble(right)),
            _ => throw new InvalidOperationException("Unsupported sort."),
        };
    }

    // The server sorts text with COLLATE "C", which is UTF-8 byte order and therefore code point order. A UTF-16
    // ordinal compare differs for characters above U+FFFF, so surrogates are moved above U+E000..U+FFFF first.
    public static int CompareCodePoints(string left, string right)
    {
        var length = Math.Min(left.Length, right.Length);
        for (var i = 0; i < length; i++)
        {
            if (left[i] == right[i]) continue;
            return Remap(left[i]).CompareTo(Remap(right[i]));
        }
        return left.Length.CompareTo(right.Length);
    }

    private static int Remap(char c) => c >= 0xE000 ? c - 0x800 : c >= 0xD800 ? c + 0x2000 : c;

    // Floats travel as text: NaN, Infinity, -Infinity and 0 literally, everything else as the hex of the binary send
    // value. This turns that back into a number PostgreSQL can parse.
    public static string FloatText(string typeName, string canonical)
    {
        if (canonical is "NaN" or "Infinity" or "-Infinity" or "0") return canonical;
        var bytes = Convert.FromHexString(canonical);
        if (BitConverter.IsLittleEndian) Array.Reverse(bytes);
        return typeName == "float4"
            ? BitConverter.ToSingle(bytes, 0).ToString("R", System.Globalization.CultureInfo.InvariantCulture)
            : BitConverter.ToDouble(bytes, 0).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static int CompareFloat(double left, double right)
    {
        var leftNan = double.IsNaN(left);
        var rightNan = double.IsNaN(right);
        if (leftNan || rightNan) return leftNan == rightNan ? 0 : leftNan ? 1 : -1;
        if (left == 0 && right == 0) return 0;
        return left.CompareTo(right);
    }

    private static string FloatExpression(string quoted, string type) =>
        $"""
        CASE
          WHEN {quoted} IS NULL THEN NULL
          WHEN {quoted} = 'NaN'::{type} THEN 'NaN'
          WHEN {quoted} = 'Infinity'::{type} THEN 'Infinity'
          WHEN {quoted} = '-Infinity'::{type} THEN '-Infinity'
          WHEN {quoted} = 0::{type} THEN '0'
          ELSE encode({type}send({quoted}), 'hex')
        END
        """;

    private static int CompareBytes(byte[] left, byte[] right)
    {
        var length = Math.Min(left.Length, right.Length);
        for (var i = 0; i < length; i++)
        {
            var cmp = left[i].CompareTo(right[i]);
            if (cmp != 0) return cmp;
        }
        return left.Length.CompareTo(right.Length);
    }

    private static DateOnly AsDate(object value) => value switch
    {
        DateOnly date => date,
        DateTime dateTime => DateOnly.FromDateTime(dateTime),
        _ => DateOnly.Parse(Convert.ToString(value)!, System.Globalization.CultureInfo.InvariantCulture),
    };

    private static DateTimeOffset AsOffset(object value) => value switch
    {
        DateTimeOffset offset => offset,
        DateTime dateTime => new DateTimeOffset(DateTime.SpecifyKind(dateTime, DateTimeKind.Utc)),
        _ => DateTimeOffset.Parse(Convert.ToString(value)!, System.Globalization.CultureInfo.InvariantCulture),
    };
}

public sealed class CompareRow
{
    public object?[] Key { get; init; } = [];
    public string?[] Values { get; init; } = [];
    public string KeyDisplay { get; init; } = "";
    public string[] ColumnNames { get; init; } = [];
}

public static class RowMerger
{
    public static void Merge(
        IEnumerator<CompareRow> source,
        IEnumerator<CompareRow> destination,
        SortKind[] keyKinds,
        Action<string, CompareRow, CompareRow?> onDifference,
        Action onMatch,
        CancellationToken cancellationToken)
    {
        var hasSource = Move(source, cancellationToken);
        var hasDestination = Move(destination, cancellationToken);
        while (hasSource || hasDestination)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!hasDestination)
            {
                onDifference("missing", source.Current, null);
                hasSource = Move(source, cancellationToken);
                continue;
            }
            if (!hasSource)
            {
                onDifference("destination-only", destination.Current, null);
                hasDestination = Move(destination, cancellationToken);
                continue;
            }
            var cmp = CompareKeys(source.Current.Key, destination.Current.Key, keyKinds);
            if (cmp == 0)
            {
                if (ValuesEqual(source.Current.Values, destination.Current.Values)) onMatch();
                else onDifference("changed", source.Current, destination.Current);
                hasSource = Move(source, cancellationToken);
                hasDestination = Move(destination, cancellationToken);
            }
            else if (cmp < 0)
            {
                onDifference("missing", source.Current, null);
                hasSource = Move(source, cancellationToken);
            }
            else
            {
                onDifference("destination-only", destination.Current, null);
                hasDestination = Move(destination, cancellationToken);
            }
        }
    }

    public static int CompareKeys(object?[] left, object?[] right, SortKind[] kinds)
    {
        for (var i = 0; i < kinds.Length; i++)
        {
            var cmp = Canonical.Compare(left[i], right[i], kinds[i]);
            if (cmp != 0) return cmp;
        }
        return 0;
    }

    public static bool ValuesEqual(string?[] left, string?[] right)
    {
        if (left.Length != right.Length) return false;
        for (var i = 0; i < left.Length; i++)
            if (!string.Equals(left[i], right[i], StringComparison.Ordinal)) return false;
        return true;
    }

    private static bool Move(IEnumerator<CompareRow> enumerator, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return enumerator.MoveNext();
    }
}
