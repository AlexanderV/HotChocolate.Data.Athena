using System.Text.Json;
using HotChocolate.Features;
using HotChocolate.Language;
using HotChocolate.Text.Json;
using HotChocolate.Types;

namespace HotChocolate.Data.Athena;

/// <summary>
/// The GraphQL scalar <c>BigDecimal</c> for <see cref="AthenaDecimal"/>. It is written as a string, because
/// JSON numbers of this length lose digits in most clients; a string or a number is accepted as input. The text is
/// the numeric string syntax of the General Decimal Arithmetic Specification without <c>Infinity</c> and <c>NaN</c>
/// (GQL-21: the scalar says so in <c>@specifiedBy</c> and in its description).
/// </summary>
public sealed class AthenaDecimalType : ScalarType<AthenaDecimal>
{
    // The section "Numeric string syntax" of the General Decimal Arithmetic Specification (IBM, Mike Cowlishaw).
    private const string Specification = "https://speleotrove.com/decimal/daconvs.html#refnumsyn";

    private const string TypeDescription =
        "An exact decimal number of any length, for example `12345678901234567890.12` or `-0.50`, written as a plain decimal string without an exponent and with its scale kept (`1.50` stays `1.50`), " +
        "so that no digit is lost: `decimal(38, s)` of Athena has more digits than a double or a .NET `decimal`; the scalar itself does not limit the number of digits. " +
        "As input a string or a number is accepted, in the numeric string syntax of the General Decimal Arithmetic Specification: " +
        "an optional sign, digits with an optional point and an optional exponent (`1.5E3` is `1500`; the exponent is at most 1000 in absolute value). " +
        "`NaN`, `Infinity`, spaces, group separators, a hexadecimal number and a text that is not a number are refused.";

    public AthenaDecimalType()
        : base("BigDecimal", BindingBehavior.Implicit)
    {
        Description = TypeDescription;
        SpecifiedBy = Specification;
    }

    public override ScalarSerializationType SerializationType => ScalarSerializationType.String;

    public override bool IsValueCompatible(IValueNode valueLiteral)
        => valueLiteral is StringValueNode or IntValueNode or FloatValueNode;

    public override bool IsValueCompatible(JsonElement inputValue)
        => inputValue.ValueKind is JsonValueKind.String or JsonValueKind.Number;

    public override object CoerceInputLiteral(IValueNode valueLiteral)
    {
        var text = valueLiteral switch
        {
            StringValueNode literal => literal.Value,
            IntValueNode literal => literal.Value,
            FloatValueNode literal => literal.Value,
            _ => null
        };

        return AthenaDecimal.TryParse(text, out var value)
            ? value
            : throw new LeafCoercionException($"`{valueLiteral}` is not a valid BigDecimal.", this, null!);
    }

    public override object CoerceInputValue(JsonElement inputValue, IFeatureProvider context)
    {
        var text = inputValue.ValueKind switch
        {
            JsonValueKind.String => inputValue.GetString(),
            JsonValueKind.Number => inputValue.GetRawText(),
            _ => null
        };

        return AthenaDecimal.TryParse(text, out var value)
            ? value
            : throw new LeafCoercionException($"`{inputValue.GetRawText()}` is not a valid BigDecimal.", this, null!);
    }

    protected override void OnCoerceOutputValue(AthenaDecimal runtimeValue, ResultElement resultValue)
        => resultValue.SetStringValue(runtimeValue.ToString().AsSpan(), false);

    protected override IValueNode OnValueToLiteral(AthenaDecimal runtimeValue) => new StringValueNode(runtimeValue.ToString());
}
