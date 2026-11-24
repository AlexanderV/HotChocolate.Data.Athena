using System.Text;
using Amazon.S3;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Where the gateway reads the rows of a finished query from.
/// </summary>
public enum AthenaResultReader
{
    /// <summary>
    /// <c>GetQueryResults</c>: pages of up to 1000 rows, each a call that Athena throttles. The default; it needs no
    /// rights on the bucket of the results.
    /// </summary>
    Api = 0,

    /// <summary>
    /// The CSV file Athena wrote to S3, read as one stream. Faster for big results and no throttling of the Athena
    /// API; needs <c>s3:GetObject</c> on the bucket of the results. A result that cannot be read like this
    /// (a statement that is not a query, a client-side encrypted file, no rights, a damaged file) is read with
    /// <see cref="Api"/> instead.
    /// </summary>
    S3 = 1
}

/// <summary>
/// Creates the S3 client a principal's results are read with. Without it the results of principals are read
/// with <c>GetQueryResults</c>, as the S3 client of the gateway would bypass the rights of the principal.
/// Registered as a singleton, see <c>AddAthenaS3ClientFactory</c>.
/// </summary>
public interface IAthenaS3ClientFactory
{
    /// <summary>
    /// Creates the client of <paramref name="principal"/>. The gateway keeps it and disposes it like the clients of
    /// <see cref="IAthenaClientFactory"/>, see <see cref="AthenaOptions.MaxPrincipalClients"/> and
    /// <see cref="AthenaOptions.PrincipalClientLifetime"/>.
    /// </summary>
    IAmazonS3 CreateClient(string principal);
}

internal sealed class DelegateAthenaS3ClientFactory(Func<string, IServiceProvider, IAmazonS3> create, IServiceProvider services)
    : IAthenaS3ClientFactory
{
    public IAmazonS3 CreateClient(string principal) => create(principal, services);
}

/// <summary>
/// Reads the records of a CSV file as Athena writes it: every value quoted, a quote inside a value doubled, a value
/// may hold line breaks. An empty field without quotes is <c>NULL</c>, <c>""</c> is an empty string.
/// </summary>
internal sealed class AthenaCsvReader(TextReader reader)
{
    private readonly char[] _buffer = new char[16 * 1024];
    private int _position;
    private int _length;

    /// <summary>The next record, <c>null</c> at the end of the file.</summary>
    /// <exception cref="FormatException">The file is not CSV.</exception>
    public async ValueTask<IReadOnlyList<string?>?> ReadRecordAsync(CancellationToken cancellationToken = default)
    {
        if (await PeekAsync(cancellationToken) == -1)
        {
            return null;
        }

        var fields = new List<string?>();
        var value = new StringBuilder();

        while (true)
        {
            value.Clear();
            var quoted = await PeekAsync(cancellationToken) == '"';

            if (quoted)
            {
                _position++;
                await ReadQuotedAsync(value, cancellationToken);
            }
            else
            {
                int next;

                while ((next = await PeekAsync(cancellationToken)) is not (-1 or ',' or '\n' or '\r'))
                {
                    value.Append((char)next);
                    _position++;
                }
            }

            fields.Add(quoted || value.Length > 0 ? value.ToString() : null);

            switch (await PeekAsync(cancellationToken))
            {
                case ',':
                    _position++;
                    continue;
                case '\r':
                    _position++;

                    if (await PeekAsync(cancellationToken) == '\n')
                    {
                        _position++;
                    }

                    return fields;
                case '\n':
                    _position++;
                    return fields;
                case -1:
                    return fields;
                default:
                    throw new FormatException("A quoted value is followed by a character that is not a separator.");
            }
        }
    }

    private async ValueTask ReadQuotedAsync(StringBuilder value, CancellationToken cancellationToken)
    {
        while (true)
        {
            var next = await PeekAsync(cancellationToken);

            if (next == -1)
            {
                throw new FormatException("A quoted value is not closed.");
            }

            _position++;

            if (next != '"')
            {
                value.Append((char)next);
            }
            else if (await PeekAsync(cancellationToken) == '"')
            {
                value.Append('"');
                _position++;
            }
            else
            {
                return;
            }
        }
    }

    private async ValueTask<int> PeekAsync(CancellationToken cancellationToken)
    {
        if (_position == _length)
        {
            _length = await reader.ReadAsync(_buffer.AsMemory(), cancellationToken);
            _position = 0;

            if (_length == 0)
            {
                return -1;
            }
        }

        return _buffer[_position];
    }
}
