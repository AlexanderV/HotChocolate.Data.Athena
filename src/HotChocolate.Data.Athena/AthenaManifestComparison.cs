using System.Text.Json;
using System.Text.Json.Nodes;

namespace HotChocolate.Data.Athena;

/// <summary>How a manifest that was made now differs from the one that was written earlier (SEC-16).</summary>
public enum AthenaManifestDifferenceKind
{
    /// <summary>The new manifest has what the old one has not.</summary>
    Added,

    /// <summary>The old manifest has what the new one has not.</summary>
    Removed,

    /// <summary>Both have it, with different values.</summary>
    Changed
}

/// <summary>One difference between two manifests, see <see cref="AthenaSqlManifest.Compare"/>.</summary>
/// <param name="Kind">How the two differ.</param>
/// <param name="Path">Where: <c>operations[dashboard].fields[orders].statements[SELECT ...].estimatedScanBytes</c>.</param>
/// <param name="Expected">The value in the manifest that was written earlier, <c>null</c> when it is not there; whole entries are JSON.</param>
/// <param name="Actual">The value in the manifest that was made now, <c>null</c> when it is not there.</param>
public sealed record AthenaManifestDifference(AthenaManifestDifferenceKind Kind, string Path, string? Expected, string? Actual)
{
    private const int MaxText = 160;

    /// <summary>One line: what differs and the values, shortened.</summary>
    public override string ToString() => Kind switch
    {
        AthenaManifestDifferenceKind.Added => $"added {Path}: {Short(Actual)}",
        AthenaManifestDifferenceKind.Removed => $"removed {Path}: {Short(Expected)}",
        _ => $"changed {Path}: {Short(Expected)} -> {Short(Actual)}"
    };

    internal static string Short(string? text)
        => text is null ? "-" : text.Length <= MaxText ? text : string.Concat(text.AsSpan(0, MaxText), "...");
}

internal static class AthenaManifestComparer
{
    // The text of a difference is read by a person: the quotes of the SQL stay quotes (\" and not \u0022).
    private static readonly JsonSerializerOptions s_text = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // The lists of the manifest whose items are matched by a key instead of by place, so that one change is one difference.
    private static readonly Dictionary<string, Func<JsonNode?, string>> s_keys = new(StringComparer.Ordinal)
    {
        ["operations"] = item => Text(item, "name"),
        ["fields"] = item => Text(item, "path"),
        ["statements"] = item => Text(item, "sql") + "\u001f" + string.Join('\u001e', (item?["parameters"] as JsonArray ?? []).Select(p => p?.ToJsonString())),
        ["errors"] = item => Text(item, "code") + "\u001f" + Text(item, "message")
    };

    public static void Compare(JsonNode? expected, JsonNode? actual, string path, string? property, List<AthenaManifestDifference> differences)
    {
        switch (expected, actual)
        {
            case (null, null):
                return;

            case (null, _):
                differences.Add(new AthenaManifestDifference(AthenaManifestDifferenceKind.Added, path, null, Show(actual)));
                return;

            case (_, null):
                differences.Add(new AthenaManifestDifference(AthenaManifestDifferenceKind.Removed, path, Show(expected), null));
                return;

            case (JsonObject left, JsonObject right):
                foreach (var key in left.Select(p => p.Key).Concat(right.Select(p => p.Key).Where(k => !left.ContainsKey(k))))
                {
                    Compare(left[key], right[key], path.Length == 0 ? key : $"{path}.{key}", key, differences);
                }

                return;

            case (JsonArray left, JsonArray right) when property is not null && s_keys.TryGetValue(property, out var key):
                CompareKeyed(left, right, path, key, differences);
                return;

            default:
                if (expected.ToJsonString() != actual.ToJsonString())
                {
                    differences.Add(new AthenaManifestDifference(AthenaManifestDifferenceKind.Changed, path, Show(expected), Show(actual)));
                }

                return;
        }
    }

    private static void CompareKeyed(JsonArray expected, JsonArray actual, string path, Func<JsonNode?, string> key, List<AthenaManifestDifference> differences)
    {
        var left = Index(expected, key);
        var right = Index(actual, key);

        foreach (var (name, item) in left)
        {
            var at = $"{path}[{Label(name)}]";

            if (right.TryGetValue(name, out var other))
            {
                Compare(item, other, at, null, differences);
            }
            else
            {
                differences.Add(new AthenaManifestDifference(AthenaManifestDifferenceKind.Removed, at, Show(item), null));
            }
        }

        foreach (var (name, item) in right.Where(p => !left.ContainsKey(p.Key)))
        {
            differences.Add(new AthenaManifestDifference(AthenaManifestDifferenceKind.Added, $"{path}[{Label(name)}]", null, Show(item)));
        }
    }

    // The same key twice (two equal statements) is told apart by its place among them.
    private static Dictionary<string, JsonNode?> Index(JsonArray items, Func<JsonNode?, string> key)
    {
        var index = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var item in items)
        {
            var name = key(item);
            counts[name] = counts.GetValueOrDefault(name) + 1;
            index[counts[name] == 1 ? name : $"{name}\u001d{counts[name]}"] = item;
        }

        return index;
    }

    private static string Text(JsonNode? item, string name)
        => item is JsonObject o && o[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;

    // The key has the parts a person does not read (the parameters, the second of two equal ones): the label is the first of it.
    private static string Label(string key)
    {
        var shown = key.Split('\u001f')[0].Split('\u001d')[0];

        return shown.Length == 0 ? "(none)" : AthenaManifestDifference.Short(shown);
    }

    private static string Show(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : node?.ToJsonString(s_text) ?? string.Empty;
}
