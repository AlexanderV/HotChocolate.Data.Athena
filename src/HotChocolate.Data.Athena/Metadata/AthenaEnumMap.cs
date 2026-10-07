using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.Serialization;

namespace HotChocolate.Data.Athena.Metadata;

/// <summary>
/// The stored form of the members of an enum: their names, the values of <see cref="EnumMemberAttribute"/>
/// or their numbers, as <see cref="AthenaEnumAttribute"/> says.
/// </summary>
internal sealed class AthenaEnumMap
{
    private static readonly ConcurrentDictionary<Type, AthenaEnumMap> s_maps = new();

    private readonly Type _type;
    private readonly bool _isFlags;
    private readonly Dictionary<object, string> _texts = [];
    private readonly Dictionary<string, object> _exact = new(StringComparer.Ordinal);
    private readonly Dictionary<string, object> _ignoreCase = new(StringComparer.OrdinalIgnoreCase);

    private AthenaEnumMap(Type type)
    {
        _type = type;
        _isFlags = type.IsDefined(typeof(FlagsAttribute));
        Storage = type.GetCustomAttribute<AthenaEnumAttribute>()?.Storage ?? AthenaEnumStorage.Name;

        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            var value = field.GetValue(null)!;
            var text = field.GetCustomAttribute<EnumMemberAttribute>()?.Value ?? field.Name;

            // Members that share a number are stored as the first of them.
            _texts.TryAdd(value, text);
            _exact.TryAdd(text, value);
            _ignoreCase.TryAdd(text, value);
            _ignoreCase.TryAdd(field.Name, value);
        }
    }

    public AthenaEnumStorage Storage { get; }

    public static AthenaEnumMap For(Type type) => s_maps.GetOrAdd(type, static t => new AthenaEnumMap(t));

    /// <summary>The number or the text <paramref name="value"/> is stored as.</summary>
    public object ToStored(Enum value)
    {
        if (Storage == AthenaEnumStorage.Number)
        {
            return Convert.ChangeType(value, Enum.GetUnderlyingType(_type), CultureInfo.InvariantCulture);
        }

        if (_texts.TryGetValue(value, out var text))
        {
            return text;
        }

        // A combination of flags is printed as "A, B".
        return _isFlags && !IsNumber(value.ToString())
            ? value.ToString()
            : throw new NotSupportedException($"`{value}` is not a member of {_type.Name}.");
    }

    /// <exception cref="FormatException"><paramref name="text"/> is not a stored member.</exception>
    public object Parse(string text)
    {
        if (Storage == AthenaEnumStorage.Number)
        {
            // The engine prints integers plainly; a decimal column may print "2.0".
            if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
                && number == decimal.Truncate(number))
            {
                var value = Enum.ToObject(_type, Convert.ChangeType(number, Enum.GetUnderlyingType(_type), CultureInfo.InvariantCulture));

                if (_isFlags || Enum.IsDefined(_type, value))
                {
                    return value;
                }
            }

            throw new FormatException($"The number is not a member of {_type.Name}.");
        }

        if (_exact.TryGetValue(text, out var member) || _ignoreCase.TryGetValue(text.Trim(), out member))
        {
            return member;
        }

        // A number in a text column is not a name; "A, B" is a combination of flags.
        return _isFlags && !IsNumber(text) && Enum.TryParse(_type, text, ignoreCase: true, out var flags)
            ? flags!
            : throw new FormatException($"The text is not a member of {_type.Name}.");
    }

    private static bool IsNumber(string text) => text.Length > 0 && (char.IsAsciiDigit(text[0]) || text[0] is '-' or '+');
}
