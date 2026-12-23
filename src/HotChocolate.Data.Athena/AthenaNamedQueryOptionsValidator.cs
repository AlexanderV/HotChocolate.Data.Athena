using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Checks the declarations of the named queries (<see cref="AthenaOptions.NamedQueries"/>) when the application starts, like the rest of
/// <see cref="AthenaOptions"/>: a declaration that cannot say which named query it is, or what its text may do, stops the start instead of
/// failing at the first request. It is registered by <c>AddAthenaNamedQuery</c>.
/// </summary>
internal sealed partial class AthenaNamedQueryOptionsValidator : IValidateOptions<AthenaOptions>
{
    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256Format();

    public ValidateOptionsResult Validate(string? name, AthenaOptions options)
    {
        var failures = new List<string>();

        void Fail(string message) => failures.Add($"AthenaOptions.{message}");

        if (options.NamedQueryCacheTime < TimeSpan.Zero)
        {
            Fail($"{nameof(options.NamedQueryCacheTime)} ({options.NamedQueryCacheTime}) must not be negative.");
        }

        foreach (var (key, declaration) in options.NamedQueries)
        {
            var at = $"{nameof(options.NamedQueries)}[\"{key}\"]";

            if (string.IsNullOrWhiteSpace(key))
            {
                Fail($"{nameof(options.NamedQueries)} has a declaration without a name.");
            }

            if (declaration is null)
            {
                Fail($"{at} must not be null.");
                continue;
            }

            if (declaration.Name is not null && declaration.Id is not null)
            {
                Fail($"{at} names the named query twice: set {nameof(declaration.Name)} or {nameof(declaration.Id)}, not both.");
            }

            if (declaration.Name is { } named && string.IsNullOrWhiteSpace(named))
            {
                Fail($"{at}.{nameof(declaration.Name)} must not be empty.");
            }

            if (declaration.Id is { } id && string.IsNullOrWhiteSpace(id))
            {
                Fail($"{at}.{nameof(declaration.Id)} must not be empty.");
            }

            if (declaration.WorkGroup is { } workGroup && string.IsNullOrWhiteSpace(workGroup))
            {
                Fail($"{at}.{nameof(declaration.WorkGroup)} must not be empty.");
            }

            if (declaration.CacheTime < TimeSpan.Zero)
            {
                Fail($"{at}.{nameof(declaration.CacheTime)} ({declaration.CacheTime}) must not be negative.");
            }

            foreach (var table in declaration.Tables)
            {
                if (string.IsNullOrWhiteSpace(table))
                {
                    Fail($"{at}.{nameof(declaration.Tables)} has an empty name.");
                    continue;
                }

                try
                {
                    AthenaTable.Parse(table);
                }
                catch (ArgumentException)
                {
                    Fail($"{at}.{nameof(declaration.Tables)} (\"{table}\") is not a table name: write it like `database.table`.");
                }
            }

            foreach (var hash in declaration.Sha256)
            {
                if (hash is null || !Sha256Format().IsMatch(hash))
                {
                    Fail($"{at}.{nameof(declaration.Sha256)} (\"{hash}\") is not a SHA-256: 64 hexadecimal digits.");
                }
            }

            // A text that nobody approved has to be held to the tables the server named; an approved one reads what its reviewer saw.
            if (declaration.Tables.Count == 0 && declaration.Sha256.Count == 0)
            {
                Fail(
                    $"{at} does not say what its text may do: list the tables it may read ({nameof(declaration.Tables)}) or approve the text ({nameof(declaration.Sha256)}).");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
