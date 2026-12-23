using System.Globalization;
using System.Text.Json;
using HotChocolate.Configuration;
using HotChocolate.Data.Filters;
using HotChocolate.Features;
using HotChocolate.Language;
using HotChocolate.Text.Json;
using HotChocolate.Types;
using HotChocolate.Types.Descriptors;
using HotChocolate.Types.Descriptors.Configurations;

namespace HotChocolate.Data.Athena;

/// <summary>
/// The GraphQL scalar <c>BigInt</c> for <see cref="long"/> (<c>bigint</c> of Athena), written as a string: a JSON
/// number above 2^53 loses digits in JavaScript. A string or a number is accepted as input.
/// <c>AddAthenaLongAsString()</c> uses it for every <see cref="long"/> of the schema;
/// <c>[GraphQLType&lt;AthenaBigIntType&gt;]</c> for one field.
/// </summary>
public sealed class AthenaBigIntType : ScalarType<long>
{
    // GQL-21. No standard describes this exact text, so the scalar has no @specifiedBy: the description is its specification.
    private const string TypeDescription =
        "A signed 64-bit integer (`bigint` of Athena: from -9223372036854775808 to 9223372036854775807), written as a decimal string, for example `\"9007199254740993\"`, " +
        "so that a client that reads JSON numbers as doubles (JavaScript) does not lose digits above 2^53. " +
        "As input a string of digits with an optional sign (`-5`, `+5`) or an integer number is accepted; " +
        "a fraction, an exponent, spaces, a hexadecimal number and a value outside the 64-bit range are refused.";

    public AthenaBigIntType()
        : base("BigInt", BindingBehavior.Explicit)
    {
        Description = TypeDescription;
    }

    public override ScalarSerializationType SerializationType => ScalarSerializationType.String;

    public override bool IsValueCompatible(IValueNode valueLiteral) => valueLiteral is StringValueNode or IntValueNode;

    public override bool IsValueCompatible(JsonElement inputValue)
        => inputValue.ValueKind is JsonValueKind.String or JsonValueKind.Number;

    public override object CoerceInputLiteral(IValueNode valueLiteral)
    {
        var text = valueLiteral switch
        {
            StringValueNode literal => literal.Value,
            IntValueNode literal => literal.Value,
            _ => null
        };

        return Parse(text) ?? throw new LeafCoercionException($"`{valueLiteral}` is not a valid BigInt.", this, null!);
    }

    public override object CoerceInputValue(JsonElement inputValue, IFeatureProvider context)
    {
        var value = inputValue.ValueKind switch
        {
            JsonValueKind.String => Parse(inputValue.GetString()),
            JsonValueKind.Number when inputValue.TryGetInt64(out var number) => number,
            _ => null
        };

        return value ?? throw new LeafCoercionException($"`{inputValue.GetRawText()}` is not a valid BigInt.", this, null!);
    }

    protected override void OnCoerceOutputValue(long runtimeValue, ResultElement resultValue)
        => resultValue.SetStringValue(runtimeValue.ToString(CultureInfo.InvariantCulture).AsSpan(), false);

    protected override IValueNode OnValueToLiteral(long runtimeValue)
        => new StringValueNode(runtimeValue.ToString(CultureInfo.InvariantCulture));

    private static long? Parse(string? text)
        => long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : null;
}

/// <summary>
/// Gives the filters the values of <see cref="AthenaBigIntType"/> where Hot Chocolate names <c>Long</c> itself:
/// its filter type of <see cref="long"/> does not follow the binding of the runtime type. A convention would
/// depend on the order of the calls, an interceptor does not.
/// </summary>
internal sealed class AthenaBigIntFilters : TypeInterceptor
{
    public override void OnAfterInitialize(ITypeDiscoveryContext discoveryContext, TypeSystemConfiguration configuration)
    {
        if (configuration is not FilterInputTypeConfiguration filter)
        {
            return;
        }

        foreach (var field in filter.Fields.OfType<FilterOperationFieldConfiguration>())
        {
            if (IsLong(field.Type) && field.Type is ExtendedTypeReference { Type.Type: var type } reference)
            {
                field.Type = discoveryContext.TypeInspector.GetTypeRef(
                    type == typeof(LongType) ? typeof(AthenaBigIntType) : typeof(ListType<AthenaBigIntType>),
                    reference.Context);
            }
        }

        if (filter.Name == "LongOperationFilterInput")
        {
            filter.Name = "BigIntOperationFilterInput";
        }
    }

    private static bool IsLong(TypeReference? reference)
        => reference is ExtendedTypeReference { Type.Type: var type } && (type == typeof(LongType) || type == typeof(ListType<LongType>));
}
