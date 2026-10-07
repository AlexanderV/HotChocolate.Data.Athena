using System.Text.Json;
using HotChocolate.Features;
using HotChocolate.Language;
using HotChocolate.Text.Json;
using HotChocolate.Types;

namespace HotChocolate.Data.Athena;

/// <summary>
/// The GraphQL scalar <c>BigDecimal</c> for <see cref="AthenaDecimal"/>. It is written as a string, because
/// JSON numbers of this length lose digits in most clients; a string or a number is accepted as input.
/// </summary>
public sealed class AthenaDecimalType : ScalarType<AthenaDecimal>
{
    public AthenaDecimalType()
        : base("BigDecimal", BindingBehavior.Implicit)
    {
        Description = "An exact decimal number of up to 38 digits, written as a string: \"12345678901234567890.12\".";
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
