namespace HotChocolate.Data.Athena;

/// <summary>The location of results in S3 for a principal, see <see cref="AthenaOptions.PrincipalOutputLocation"/>.</summary>
internal static class AthenaOutputLocation
{
    internal const string Placeholder = "{principal}";

    /// <summary>
    /// Writes <paramref name="principal"/> into <paramref name="template"/>. The principal comes from the code of the server,
    /// but may be a name or an address of a person: it is escaped to one segment of the key (no <c>/</c>), and a segment
    /// that would be the current or the parent folder is escaped too. Different principals give different locations.
    /// </summary>
    public static string Expand(string template, string principal)
    {
        var segment = Uri.EscapeDataString(principal);

        // The dots of "." and ".." are not escaped by the URI rules; as a key they would name a folder.
        if (segment.All(c => c == '.'))
        {
            segment = segment.Replace(".", "%2E", StringComparison.Ordinal);
        }

        return template.Replace(Placeholder, segment, StringComparison.Ordinal);
    }

    /// <summary>What is wrong with a template, or <c>null</c>.</summary>
    public static string? Problem(string template)
    {
        if (!template.StartsWith("s3://", StringComparison.Ordinal))
        {
            return "is not an S3 location: it starts with \"s3://\"";
        }

        var first = template.IndexOf(Placeholder, StringComparison.Ordinal);

        if (first < 0)
        {
            return $"has no {Placeholder}: every principal would get the same location";
        }

        if (template.IndexOf(Placeholder, first + Placeholder.Length, StringComparison.Ordinal) >= 0)
        {
            return $"has {Placeholder} more than once: write it once";
        }

        var rest = template.Remove(first, Placeholder.Length);

        if (rest.Contains('{') || rest.Contains('}'))
        {
            return $"has a brace that is not {Placeholder}";
        }

        // s3://{principal}/ would make the bucket a name of the principal.
        if (first <= "s3://".Length || !template["s3://".Length..first].Contains('/'))
        {
            return $"puts {Placeholder} into the name of the bucket: name the bucket and put {Placeholder} in the prefix";
        }

        return null;
    }
}
