using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace HotChocolate.Data.Athena.Metadata;

/// <summary>
/// The <c>ipaddress</c> of the engine as an <see cref="IPAddress"/> (TYPE-13). The engine keeps an address in 16 bytes, an IPv4 address
/// as <c>::ffff:a.b.c.d</c>, and prints those as dotted decimals (<c>192.168.0.1</c>) and the others in the compressed form of
/// <c>2001:db8::1</c>; it compares and sorts by the bytes, so every IPv4 address stands between <c>::</c> … <c>::ffff:0.0.0.0</c> and the IPv6
/// addresses above <c>::ffff:255.255.255.255</c>. A literal is <c>IPADDRESS '10.0.0.1'</c>, a text is not compared with an address.
/// </summary>
/// <remarks>
/// What .NET reads as an address is wider than what the engine does: <c>1</c> is <c>0.0.0.1</c>, <c>1.2.3</c> is <c>1.2.0.3</c>,
/// <c>010.0.0.1</c> has a leading zero that some libraries take for octal, a scope (<c>fe80::1%2</c>) and brackets are accepted. A text
/// that a client sends or a column holds is read here only in the forms the engine reads too (Trino 435 refuses <c>1.2.3.04</c>).
/// </remarks>
internal static partial class AthenaIpAddress
{
    // Four decimal numbers of 0 to 255 without a leading zero. \z, not $: the latter allows a line feed at the end.
    private const string Octet = "(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9]?[0-9])";

    [GeneratedRegex("^" + Octet + @"(?:\." + Octet + @"){3}\z")]
    private static partial Regex Dotted();

    // The characters an IPv6 address has, a dotted IPv4 tail included; no scope, no brackets, no prefix.
    [GeneratedRegex(@"^[0-9A-Fa-f:.]+\z")]
    private static partial Regex Characters();

    /// <summary>Reads <paramref name="text"/> as an address: dotted IPv4, or IPv6 in any of its forms the engine reads (not with a scope, a prefix or brackets).</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out IPAddress? address)
    {
        address = null;

        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        if (!text.Contains(':'))
        {
            return Dotted().IsMatch(text) && IPAddress.TryParse(text, out address);
        }

        if (!Characters().IsMatch(text))
        {
            return false;
        }

        // The dotted tail of an IPv6 address follows the same rules as an IPv4 address of its own.
        var tail = text[(text.LastIndexOf(':') + 1)..];

        if (text.Contains('.') && !Dotted().IsMatch(tail))
        {
            return false;
        }

        // With a colon in it, the text is IPv6 or nothing.
        return IPAddress.TryParse(text, out address);
    }

    /// <exception cref="FormatException">The text is no address.</exception>
    public static IPAddress Parse(string text)
        => TryParse(text, out var address) ? address : throw new FormatException("The text is not an IPv4 or an IPv6 address.");

    /// <summary>
    /// The text of <paramref name="address"/>: dotted decimals, or the compressed form in lower case. The scope of an IPv6 address
    /// (<c>fe80::1%7</c>) names an interface of this computer: the engine has none and drops it, so it is not written.
    /// </summary>
    public static string Format(IPAddress address)
        => address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0
            ? new IPAddress(address.GetAddressBytes()).ToString()
            : address.ToString();

    /// <summary>The literal of the engine for <paramref name="address"/>: <c>IPADDRESS '10.0.0.1'</c>.</summary>
    public static string Literal(IPAddress address) => $"IPADDRESS '{Format(address)}'";

    // The operators an expression tree needs for the comparison of addresses, which the class has none of: the translator of
    // predicates reads the kind of the node and never calls them. The order is that of the engine: by the 16 bytes.
    public static bool Greater(IPAddress left, IPAddress right) => Compare(left, right) > 0;

    public static bool GreaterOrEqual(IPAddress left, IPAddress right) => Compare(left, right) >= 0;

    public static bool Less(IPAddress left, IPAddress right) => Compare(left, right) < 0;

    public static bool LessOrEqual(IPAddress left, IPAddress right) => Compare(left, right) <= 0;

    private static int Compare(IPAddress left, IPAddress right)
        => Bytes(left).AsSpan().SequenceCompareTo(Bytes(right));

    // An IPv4 address is the 16 bytes of ::ffff:a.b.c.d.
    private static byte[] Bytes(IPAddress address) => address.MapToIPv6().GetAddressBytes();
}

/// <summary>An address in a cursor is its text, the way the engine prints it.</summary>
internal sealed class AthenaIpAddressJsonConverter : JsonConverter<IPAddress>
{
    public override IPAddress Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => AthenaIpAddress.TryParse(reader.GetString(), out var address)
            ? address
            : throw new JsonException("The value is not an IP address.");

    public override void Write(Utf8JsonWriter writer, IPAddress value, JsonSerializerOptions options)
        => writer.WriteStringValue(AthenaIpAddress.Format(value));
}
