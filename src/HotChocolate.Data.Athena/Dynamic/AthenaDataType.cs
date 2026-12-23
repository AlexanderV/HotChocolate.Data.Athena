using System.Globalization;
using System.Text;

namespace HotChocolate.Data.Athena;

/// <summary>The kinds of the types of Athena columns the library reads (HC-10).</summary>
public enum AthenaTypeKind
{
    Boolean,
    TinyInt,
    SmallInt,
    Integer,
    BigInt,
    Real,
    Double,
    Decimal,
    Char,
    Varchar,
    Binary,
    Date,
    Time,
    Timestamp,
    TimestampWithTimeZone,
    Json,
    Uuid,
    Array,
    Map,
    Row,

    /// <summary><c>interval day to second</c>, a <see cref="TimeSpan"/> (TYPE-12). <c>interval year to month</c> is not a kind: a month has no length of a <see cref="TimeSpan"/>.</summary>
    IntervalDayToSecond,

    /// <summary><c>ipaddress</c>, an <see cref="System.Net.IPAddress"/> (TYPE-13).</summary>
    IpAddress
}

/// <summary>A field of a <c>row</c> (<c>struct</c>); a row whose fields have no names has none.</summary>
public sealed record AthenaRowField(string? Name, AthenaDataType Type);

/// <summary>
/// The type of a column of an Athena table, written as the catalog writes it: <c>bigint</c>, <c>decimal(10,2)</c>,
/// <c>array&lt;string&gt;</c>, <c>map&lt;string,int&gt;</c>, <c>struct&lt;a:int,b:string&gt;</c> (Hive), or as the engine does:
/// <c>array(varchar)</c>, <c>row(a integer, b varchar)</c>, <c>timestamp(3) with time zone</c> (Trino) (HC-10).
/// </summary>
public sealed class AthenaDataType : IEquatable<AthenaDataType>
{
    private static readonly AthenaDataType[] s_simple = Enum.GetValues<AthenaTypeKind>().Select(k => new AthenaDataType(k)).ToArray();

    private AthenaDataType(AthenaTypeKind kind) => Kind = kind;

    public AthenaTypeKind Kind { get; }

    /// <summary>The digits of a <c>decimal</c>; <c>null</c> for the other types.</summary>
    public int? Precision { get; private init; }

    /// <summary>The digits of a <c>decimal</c> after the point; <c>null</c> for the other types.</summary>
    public int? Scale { get; private init; }

    /// <summary>The length of a <c>char(n)</c> or <c>varchar(n)</c>; <c>null</c> for a <c>varchar</c> without one and for the other types.</summary>
    public int? Length { get; private init; }

    /// <summary>The element of an array.</summary>
    public AthenaDataType? Element { get; private init; }

    /// <summary>The key of a map.</summary>
    public AthenaDataType? Key { get; private init; }

    /// <summary>The value of a map.</summary>
    public AthenaDataType? Value { get; private init; }

    /// <summary>The fields of a row, in the order they are in.</summary>
    public IReadOnlyList<AthenaRowField> Fields { get; private init; } = [];

    /// <summary>A type of a kind that has no parameters; <see cref="Decimal"/>, <see cref="Char"/>, <see cref="Varchar"/>, <see cref="ArrayOf"/>, <see cref="MapOf"/> and <see cref="RowOf"/> make the others.</summary>
    public static AthenaDataType Of(AthenaTypeKind kind)
        => kind is AthenaTypeKind.Decimal or AthenaTypeKind.Char or AthenaTypeKind.Array or AthenaTypeKind.Map or AthenaTypeKind.Row
            ? throw new ArgumentException($"A {kind} has parameters: make it with its own method.", nameof(kind))
            : s_simple[(int)kind];

    public static AthenaDataType Decimal(int precision = 10, int scale = 0)
        => precision is < 1 or > 38
            ? throw new ArgumentOutOfRangeException(nameof(precision), "The precision of a decimal is 1 to 38.")
            : scale < 0 || scale > precision
                ? throw new ArgumentOutOfRangeException(nameof(scale), "The scale of a decimal is 0 to its precision.")
                : new AthenaDataType(AthenaTypeKind.Decimal) { Precision = precision, Scale = scale };

    public static AthenaDataType Char(int length = 1)
        => length < 1
            ? throw new ArgumentOutOfRangeException(nameof(length), "The length of a char is at least 1.")
            : new AthenaDataType(AthenaTypeKind.Char) { Length = length };

    /// <summary>A <c>varchar</c>, <c>string</c> in the catalog; <paramref name="length"/> is <c>null</c> when it has none.</summary>
    public static AthenaDataType Varchar(int? length = null)
        => length is < 1
            ? throw new ArgumentOutOfRangeException(nameof(length), "The length of a varchar is at least 1.")
            : new AthenaDataType(AthenaTypeKind.Varchar) { Length = length };

    public static AthenaDataType ArrayOf(AthenaDataType element)
    {
        ArgumentNullException.ThrowIfNull(element);

        return new AthenaDataType(AthenaTypeKind.Array) { Element = element };
    }

    public static AthenaDataType MapOf(AthenaDataType key, AthenaDataType value)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);

        return new AthenaDataType(AthenaTypeKind.Map) { Key = key, Value = value };
    }

    /// <summary>A row; either every field has a name, or none has.</summary>
    public static AthenaDataType RowOf(IEnumerable<AthenaRowField> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);

        var list = fields.ToArray();

        if (list.Length == 0)
        {
            throw new ArgumentException("A row has at least one field.", nameof(fields));
        }

        if (list.Any(f => f.Name is null) && list.Any(f => f.Name is not null))
        {
            throw new ArgumentException("Either every field of a row has a name or none has.", nameof(fields));
        }

        if (list.Where(f => f.Name is not null).GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
        {
            throw new ArgumentException("The fields of a row have different names.", nameof(fields));
        }

        return new AthenaDataType(AthenaTypeKind.Row) { Fields = list };
    }

    /// <summary>Reads a type; see the class for what is understood.</summary>
    /// <exception cref="FormatException">The text is not a type the library knows.</exception>
    public static AthenaDataType Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        try
        {
            var reader = new TypeReader(text);
            var type = reader.ReadType();
            reader.ExpectEnd();

            return type;
        }
        catch (ArgumentException ex)
        {
            // A precision, a scale or a length the type does not take.
            throw new FormatException($"`{text}` is not a type of Athena: {ex.Message}", ex);
        }
    }

    public static bool TryParse(string? text, out AthenaDataType? type)
    {
        type = null;

        if (text is null)
        {
            return false;
        }

        try
        {
            type = Parse(text);

            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>The type as the engine writes it: <c>array(varchar)</c>, <c>row(a integer, b varchar)</c>.</summary>
    public override string ToString()
        => Kind switch
        {
            AthenaTypeKind.Boolean => "boolean",
            AthenaTypeKind.TinyInt => "tinyint",
            AthenaTypeKind.SmallInt => "smallint",
            AthenaTypeKind.Integer => "integer",
            AthenaTypeKind.BigInt => "bigint",
            AthenaTypeKind.Real => "real",
            AthenaTypeKind.Double => "double",
            AthenaTypeKind.Decimal => $"decimal({Precision}, {Scale})",
            AthenaTypeKind.Char => $"char({Length})",
            AthenaTypeKind.Varchar => Length is { } length ? $"varchar({length})" : "varchar",
            AthenaTypeKind.Binary => "varbinary",
            AthenaTypeKind.Date => "date",
            AthenaTypeKind.Time => "time",
            AthenaTypeKind.Timestamp => "timestamp",
            AthenaTypeKind.TimestampWithTimeZone => "timestamp with time zone",
            AthenaTypeKind.Json => "json",
            AthenaTypeKind.Uuid => "uuid",
            AthenaTypeKind.IntervalDayToSecond => "interval day to second",
            AthenaTypeKind.IpAddress => "ipaddress",
            AthenaTypeKind.Array => $"array({Element})",
            AthenaTypeKind.Map => $"map({Key}, {Value})",
            _ => $"row({string.Join(", ", Fields.Select(f => f.Name is null ? f.Type.ToString() : $"{f.Name} {f.Type}"))})"
        };

    public bool Equals(AthenaDataType? other) => other is not null && ToString() == other.ToString();

    public override bool Equals(object? obj) => obj is AthenaDataType other && Equals(other);

    public override int GetHashCode() => ToString().GetHashCode();

    // Reads the types of a catalog: the words are the same in both ways of writing, the brackets and the field separators are not.
    private sealed class TypeReader
    {
        private readonly string _text;
        private readonly List<(string Text, bool Word, bool Quoted)> _tokens = [];
        private int _position;

        public TypeReader(string text)
        {
            _text = text;
            Tokenize();
        }

        public AthenaDataType ReadType()
        {
            var word = ReadWord().ToLowerInvariant();

            switch (word)
            {
                case "boolean":
                    return Of(AthenaTypeKind.Boolean);
                case "tinyint":
                    return Of(AthenaTypeKind.TinyInt);
                case "smallint":
                    return Of(AthenaTypeKind.SmallInt);
                case "int" or "integer":
                    return Of(AthenaTypeKind.Integer);
                case "bigint":
                    return Of(AthenaTypeKind.BigInt);
                case "float" or "real":
                    return Of(AthenaTypeKind.Real);
                case "double":
                    TakeWord("precision");

                    return Of(AthenaTypeKind.Double);
                case "decimal" or "numeric" or "dec":
                    {
                        var arguments = ReadNumbers();

                        return arguments.Count switch
                        {
                            0 => Decimal(),
                            1 => Decimal(arguments[0]),
                            2 => Decimal(arguments[0], arguments[1]),
                            _ => throw Error("A decimal has a precision and a scale.")
                        };
                    }

                case "string":
                    return Varchar();
                case "varchar":
                    {
                        var arguments = ReadNumbers();

                        return arguments.Count switch
                        {
                            0 => Varchar(),
                            1 => Varchar(arguments[0]),
                            _ => throw Error("A varchar has a length.")
                        };
                    }

                case "char":
                    {
                        var arguments = ReadNumbers();

                        return arguments.Count switch
                        {
                            0 => Char(),
                            1 => Char(arguments[0]),
                            _ => throw Error("A char has a length.")
                        };
                    }

                case "binary" or "varbinary":
                    return Of(AthenaTypeKind.Binary);
                case "date":
                    return Of(AthenaTypeKind.Date);
                case "time":
                    ReadNumbers();
                    SkipTimeZone();

                    return Of(AthenaTypeKind.Time);
                case "timestamp":
                    ReadNumbers();

                    return SkipTimeZone() ? Of(AthenaTypeKind.TimestampWithTimeZone) : Of(AthenaTypeKind.Timestamp);
                case "json":
                    return Of(AthenaTypeKind.Json);
                case "uuid":
                    return Of(AthenaTypeKind.Uuid);
                case "interval":
                    return ReadInterval();
                case "ipaddress":
                    return Of(AthenaTypeKind.IpAddress);
                case "array":
                    {
                        var closing = Open();
                        var element = ReadType();
                        Close(closing);

                        return ArrayOf(element);
                    }

                case "map":
                    {
                        var closing = Open();
                        var key = ReadType();
                        Expect(",");
                        var value = ReadType();
                        Close(closing);

                        return MapOf(key, value);
                    }

                case "struct" or "row":
                    {
                        var closing = Open();
                        var fields = new List<AthenaRowField> { ReadField() };

                        while (Take(","))
                        {
                            fields.Add(ReadField());
                        }

                        Close(closing);

                        return RowOf(fields);
                    }

                default:
                    throw Error($"`{word}` is not a type the library knows.");
            }
        }

        // The engine has two intervals: one counts in days to milliseconds, which a TimeSpan holds, the other in months, which it does not.
        private AthenaDataType ReadInterval()
        {
            var from = ReadWord().ToLowerInvariant();

            if (from == "year")
            {
                ExpectWord("to");
                ExpectWord("month");

                throw Error("An `interval year to month` counts in months, which a TimeSpan does not hold: only `interval day to second` is read.");
            }

            if (from != "day")
            {
                throw Error($"`interval {from}` is not an interval of the engine: only `interval day to second` is read.");
            }

            ExpectWord("to");
            ExpectWord("second");

            return Of(AthenaTypeKind.IntervalDayToSecond);
        }

        public void ExpectEnd()
        {
            if (_position < _tokens.Count)
            {
                throw Error($"`{_tokens[_position].Text}` is not expected here.");
            }
        }

        // Hive writes name:type, Trino name type, and a row without names only the type. A word that begins a type and is followed by
        // what ends it or what continues it (`interval day to second`) is a type; otherwise it is the name of the field.
        private AthenaRowField ReadField()
        {
            var (text, word, quoted) = Peek(0);

            if (quoted)
            {
                _position++;
                Take(":");

                return new AthenaRowField(text, ReadType());
            }

            if (!word)
            {
                throw Error("A field of a row has a name or a type.");
            }

            var next = Peek(1).Text;

            if (next == ":")
            {
                _position += 2;

                return new AthenaRowField(text, ReadType());
            }

            var isType = next is "," or ")" or ">" or "(" or "<" or "" or "with" or "without" or "precision" or "day" or "year";

            return isType ? new AthenaRowField(null, ReadType()) : new AthenaRowField(ReadWord(), ReadType());
        }

        private string Open()
        {
            if (Take("<"))
            {
                return ">";
            }

            if (Take("("))
            {
                return ")";
            }

            throw Error("An opening bracket is missing.");
        }

        private void Close(string closing) => Expect(closing);

        private List<int> ReadNumbers()
        {
            var numbers = new List<int>();

            if (!Take("("))
            {
                return numbers;
            }

            do
            {
                var token = ReadWord();

                if (!int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                {
                    throw Error($"`{token}` is not a number.");
                }

                numbers.Add(number);
            }
            while (Take(","));

            Expect(")");

            return numbers;
        }

        // `with time zone` makes the type one with a zone; `without time zone` does not.
        private bool SkipTimeZone()
        {
            var withZone = false;

            if (TakeWord("with"))
            {
                withZone = true;
            }
            else if (!TakeWord("without"))
            {
                return false;
            }

            ExpectWord("time");
            ExpectWord("zone");

            return withZone;
        }

        private string ReadWord()
        {
            var (text, word, quoted) = Peek(0);

            if (!word && !quoted)
            {
                throw Error(text.Length == 0 ? "The type ends too soon." : $"`{text}` is not expected here.");
            }

            _position++;

            return text;
        }

        private bool Take(string symbol)
        {
            if (Peek(0).Text == symbol && !Peek(0).Word && !Peek(0).Quoted)
            {
                _position++;

                return true;
            }

            return false;
        }

        private bool TakeWord(string word)
        {
            if (Peek(0) is { Word: true } token && string.Equals(token.Text, word, StringComparison.OrdinalIgnoreCase))
            {
                _position++;

                return true;
            }

            return false;
        }

        private void Expect(string symbol)
        {
            if (!Take(symbol))
            {
                throw Error($"`{symbol}` is missing.");
            }
        }

        private void ExpectWord(string word)
        {
            if (!TakeWord(word))
            {
                throw Error($"`{word}` is missing.");
            }
        }

        private (string Text, bool Word, bool Quoted) Peek(int ahead)
            => _position + ahead < _tokens.Count ? _tokens[_position + ahead] : ("", false, false);

        private FormatException Error(string message) => new($"`{_text}` is not a type of Athena: {message}");

        private void Tokenize()
        {
            for (var i = 0; i < _text.Length;)
            {
                var c = _text[i];

                if (char.IsWhiteSpace(c))
                {
                    i++;
                }
                else if (c is '<' or '>' or '(' or ')' or ',' or ':')
                {
                    _tokens.Add((c.ToString(), false, false));
                    i++;
                }
                else if (c is '"' or '`')
                {
                    var name = new StringBuilder();
                    var end = i + 1;

                    while (end < _text.Length && _text[end] != c)
                    {
                        name.Append(_text[end++]);
                    }

                    if (end >= _text.Length || name.Length == 0)
                    {
                        throw Error("A quoted name is not closed or is empty.");
                    }

                    _tokens.Add((name.ToString(), false, true));
                    i = end + 1;
                }
                else if (char.IsLetterOrDigit(c) || c == '_')
                {
                    var end = i;

                    while (end < _text.Length && (char.IsLetterOrDigit(_text[end]) || _text[end] == '_'))
                    {
                        end++;
                    }

                    _tokens.Add((_text[i..end], true, false));
                    i = end;
                }
                else
                {
                    throw Error($"`{c}` is not expected here.");
                }
            }
        }
    }
}
