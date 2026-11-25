using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using HotChocolate.Types;
using HotChocolate.Types.Descriptors;

namespace HotChocolate.Data.Athena;

/// <summary>
/// An argument of the field of a computed column (SRC-14): <c>priceIn(rate: 1.1)</c>. The column is written with
/// <see cref="AthenaExpressionAttribute"/>, its places <c>{rate}</c> take the values of the arguments as escaped literals of
/// their types, never as text of the client. The value is the one the column has in this query, so the column cannot be
/// filtered, sorted or grouped by (they have no place for an argument), and a field that is selected twice has to have the
/// same arguments both times.
/// </summary>
/// <example>
/// <code>
/// [AthenaExpression("round(\"price\" * {rate}, 2)")]
/// [AthenaArgument("rate", typeof(decimal), Min = 0.01, Max = 100)]
/// public decimal? PriceIn { get; set; }
/// </code>
/// </example>
/// <param name="name">The name of the argument and of its place in the expression.</param>
/// <param name="type">The type of the value: text, a number, a date, <c>bool</c>, <c>Guid</c> or an enum (whose names are the values the client may use).</param>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = true)]
public sealed partial class AthenaArgumentAttribute(string name, Type type) : ObjectFieldDescriptorAttribute
{
    private static readonly Type[] s_types =
    [
        typeof(string), typeof(bool), typeof(int), typeof(long), typeof(short), typeof(decimal), typeof(double), typeof(float),
        typeof(DateOnly), typeof(DateTimeOffset), typeof(Guid)
    ];

    /// <summary>The name of the argument and of its place <c>{name}</c> in the expression.</summary>
    public string Name { get; } = name;

    /// <summary>The type of the value.</summary>
    public Type Type { get; } = Nullable.GetUnderlyingType(type) ?? type;

    /// <summary>
    /// The value of an argument the client left out. Without it the argument is required. A constant of the attribute:
    /// a number is converted to <see cref="Type"/>.
    /// </summary>
    public object? Default { get; set; }

    /// <summary>The smallest number the client may give, <c>NaN</c> for no limit.</summary>
    public double Min { get; set; } = double.NaN;

    /// <summary>The biggest number the client may give, <c>NaN</c> for no limit.</summary>
    public double Max { get; set; } = double.NaN;

    /// <summary>The longest text the client may give.</summary>
    public int MaxLength { get; set; } = 256;

    internal bool IsRequired => Default is null;

    [GeneratedRegex(@"\{([A-Za-z_][A-Za-z0-9_]*)\}")]
    internal static partial Regex Place();

    protected override void OnConfigure(IDescriptorContext context, IObjectFieldDescriptor descriptor, MemberInfo? member)
    {
        if (string.IsNullOrWhiteSpace(Name) || !Place().IsMatch($"{{{Name}}}"))
        {
            throw new SchemaException(SchemaErrorBuilder.New()
                .SetMessage($"The argument name \"{Name}\" of `{member?.DeclaringType?.Name}.{member?.Name}` is not a name: use letters, digits and underscores.")
                .Build());
        }

        if (!Type.IsEnum && !s_types.Contains(Type))
        {
            throw new SchemaException(SchemaErrorBuilder.New()
                .SetMessage($"The argument `{Name}` of `{member?.DeclaringType?.Name}.{member?.Name}` has the type {Type.Name}: use a string, a number, a date, bool, Guid or an enum.")
                .Build());
        }

        descriptor.Argument(Name, a =>
        {
            // A required argument of a value type is non-null by its type; a text is checked when it arrives.
            a.Type(IsRequired || !Type.IsValueType ? Type : typeof(Nullable<>).MakeGenericType(Type));

            if (Default is not null)
            {
                a.DefaultValue(Convert(Default));
            }
        });
    }

    /// <summary>The value as <see cref="Type"/>, a constant of the attribute converted.</summary>
    internal object Convert(object value)
        => Type.IsEnum
            ? Enum.ToObject(Type, value)
            : System.Convert.ChangeType(value, Type, CultureInfo.InvariantCulture);
}
