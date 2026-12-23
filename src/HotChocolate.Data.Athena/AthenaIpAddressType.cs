using System.Net;
using System.Text.Json;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Filters;
using HotChocolate.Features;
using HotChocolate.Language;
using HotChocolate.Text.Json;
using HotChocolate.Types;

namespace HotChocolate.Data.Athena;

/// <summary>
/// The GraphQL scalar <c>IpAddress</c> for <see cref="IPAddress"/> (<c>ipaddress</c> of the engine): an IPv4 address in dotted decimals
/// (<c>"192.168.0.1"</c>) or an IPv6 address (<c>"2001:db8::1"</c>), written as a string. As input it takes the forms the engine takes
/// and no others: no scope (<c>fe80::1%2</c>), no prefix (<c>10.0.0.0/8</c>), no brackets, no leading zeros and no number
/// (<c>2130706433</c>). <c>AddAthenaTypes()</c> binds it, and <c>AddAthenaFiltering()</c> calls that (TYPE-13).
/// </summary>
public sealed class AthenaIpAddressType : ScalarType<IPAddress>
{
    public AthenaIpAddressType()
        : base("IpAddress", BindingBehavior.Implicit)
    {
        Description = "An IPv4 address in dotted decimals or an IPv6 address, written as a string: \"192.168.0.1\", \"2001:db8::1\". "
            + "A scope, a prefix, brackets and leading zeros are not accepted.";
    }

    public override ScalarSerializationType SerializationType => ScalarSerializationType.String;

    public override bool IsValueCompatible(IValueNode valueLiteral) => valueLiteral is StringValueNode;

    public override bool IsValueCompatible(JsonElement inputValue) => inputValue.ValueKind is JsonValueKind.String;

    public override object CoerceInputLiteral(IValueNode valueLiteral)
        => (valueLiteral is StringValueNode literal ? Parse(literal.Value) : null)
            ?? throw new LeafCoercionException("The value is not a valid IpAddress: it is an IPv4 or an IPv6 address, as text.", this, null!);

    public override object CoerceInputValue(JsonElement inputValue, IFeatureProvider context)
        => (inputValue.ValueKind is JsonValueKind.String ? Parse(inputValue.GetString()) : null)
            ?? throw new LeafCoercionException("The value is not a valid IpAddress: it is an IPv4 or an IPv6 address, as text.", this, null!);

    protected override void OnCoerceOutputValue(IPAddress runtimeValue, ResultElement resultValue)
        => resultValue.SetStringValue(AthenaIpAddress.Format(runtimeValue).AsSpan(), false);

    protected override IValueNode OnValueToLiteral(IPAddress runtimeValue) => new StringValueNode(AthenaIpAddress.Format(runtimeValue));

    private static IPAddress? Parse(string? text) => AthenaIpAddress.TryParse(text, out var address) ? address : null;
}

/// <summary>
/// The filter of <see cref="IPAddress"/> in <c>where</c>: <c>IpAddressOperationFilterInput</c> with <c>eq</c>, <c>neq</c>, <c>gt</c>, <c>gte</c>,
/// <c>lt</c>, <c>lte</c>, <c>in</c>, <c>nin</c> and their negations. The addresses are compared the way the engine orders them, by the 16 bytes
/// (TYPE-13); <c>AddAthenaFiltering()</c> binds it.
/// </summary>
public sealed class AthenaIpAddressOperationFilterInputType : ComparableOperationFilterInputType<IPAddress>
{
    protected override void Configure(IFilterInputTypeDescriptor descriptor)
    {
        base.Configure(descriptor);
        descriptor.Name("IpAddressOperationFilterInput");
    }
}

/// <summary>
/// A column of text that holds addresses, as an <see cref="IPAddress"/> property (TYPE-13): <c>[AthenaConverter(typeof(AthenaIpAddressTextConverter))]</c>.
/// The column is read as an address and compared as the text it is, <c>"label" = '10.0.0.1'</c>, with the text of the canonical form
/// (<c>2001:db8::1</c>, not <c>2001:DB8:0:0:0:0:0:1</c>): a column that holds another form of the same address does not match it, and
/// <c>gt</c> and <c>lt</c> follow the order of the text, not of the addresses. To compare addresses as addresses use
/// <c>[AthenaColumn(TryCast = true)]</c> instead, which has the engine cast the column to <c>ipaddress</c>.
/// </summary>
public sealed class AthenaIpAddressTextConverter : AthenaValueConverter<IPAddress, string>
{
    public override IPAddress FromStored(string stored) => AthenaIpAddress.Parse(stored);

    public override string ToStored(IPAddress model) => AthenaIpAddress.Format(model);
}
