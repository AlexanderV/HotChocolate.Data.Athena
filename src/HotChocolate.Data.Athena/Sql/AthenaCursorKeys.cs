using System.Security.Cryptography;
using System.Text;

namespace HotChocolate.Data.Athena.Sql;

/// <summary>
/// The keys that protect the cursors the gateway issues: the first one signs (and encrypts, when asked), every one of
/// them verifies (and decrypts). Replacing a key in <see cref="AthenaOptions.CursorSigningKey"/> and keeping the old one in
/// <see cref="AthenaOptions.PreviousCursorSigningKeys"/> does not invalidate the cursors that were issued.
/// </summary>
public sealed class AthenaCursorKeys
{
    private readonly byte[][] _ring;

    /// <param name="signing">The key that signs and encrypts what is issued from now on.</param>
    /// <param name="previous">The keys that were in use before: they verify and decrypt, they never sign.</param>
    /// <param name="encrypt">Hide the content of the cursors that are issued. What was issued before is accepted either way.</param>
    public AthenaCursorKeys(byte[] signing, IEnumerable<byte[]>? previous = null, bool encrypt = false)
    {
        ArgumentNullException.ThrowIfNull(signing);

        _ring = [signing, .. previous ?? []];
        Encrypt = encrypt;
    }

    /// <summary>Whether the cursors that are issued hide their content.</summary>
    public bool Encrypt { get; }

    /// <summary>The key that signs.</summary>
    internal byte[] Signing => _ring[0];

    /// <summary>A bare key is a ring of one, as the keys were before the ring.</summary>
    public static implicit operator AthenaCursorKeys?(byte[]? signing) => signing is null ? null : new AthenaCursorKeys(signing);

    /// <summary>
    /// Makes the token of a cursor out of its content. <paramref name="purpose"/> keeps a token of one kind from being taken for
    /// another, <paramref name="binding"/> ties it to what it was issued for.
    /// </summary>
    internal string Protect(byte[] content, string purpose, string binding)
        => Encrypt ? Seal(content, purpose, binding) : Sign(content, purpose, binding);

    /// <summary>
    /// The content of a token any key of the ring made, signed or encrypted whatever <see cref="Encrypt"/> says.
    /// </summary>
    /// <exception cref="FormatException">The token was not issued by a key of the ring for this purpose and binding.</exception>
    internal byte[] Unprotect(string token, string purpose, string binding)
    {
        var separator = token.IndexOf('.');

        return separator < 0
            ? Open(Convert.FromBase64String(token), purpose, binding)
            : Verify(token[..separator], token[(separator + 1)..], purpose, binding);
    }

    /// <summary>A token that is signed and never encrypted, for what a client may read: the handle of a query.</summary>
    internal string Sign(byte[] content, string purpose, string binding)
    {
        var payload = Convert.ToBase64String(content);

        return $"{payload}.{Signature(payload, Signing, purpose, binding)}";
    }

    private byte[] Verify(string payload, string signature, string purpose, string binding)
    {
        var given = Encoding.ASCII.GetBytes(signature);
        var valid = false;

        // Every key is tried, so the time says nothing about which of them made the signature.
        foreach (var key in _ring)
        {
            valid |= CryptographicOperations.FixedTimeEquals(given, Encoding.ASCII.GetBytes(Signature(payload, key, purpose, binding)));
        }

        return valid
            ? Convert.FromBase64String(payload)
            : throw new FormatException("The signature of the cursor is not valid.");
    }

    // The same text as before the ring existed, so the cursors that were issued stay valid.
    private static string Signature(string payload, byte[] key, string purpose, string binding)
        => Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{purpose}{payload}\n{binding}")));

    private const int NonceSize = 12;
    private const int TagSize = 16;

    // nonce | tag | ciphertext. What the cursor is for and what it is bound to are authenticated with it.
    private string Seal(byte[] content, string purpose, string binding)
    {
        var token = new byte[NonceSize + TagSize + content.Length];
        var nonce = token.AsSpan(0, NonceSize);
        var tag = token.AsSpan(NonceSize, TagSize);

        RandomNumberGenerator.Fill(nonce);

        using var aes = new AesGcm(EncryptionKey(Signing), TagSize);
        aes.Encrypt(nonce, content, token.AsSpan(NonceSize + TagSize), tag, Associated(purpose, binding));

        return Convert.ToBase64String(token);
    }

    private byte[] Open(byte[] token, string purpose, string binding)
    {
        if (token.Length < NonceSize + TagSize)
        {
            throw new FormatException("The cursor is too short.");
        }

        var associated = Associated(purpose, binding);
        var content = new byte[token.Length - NonceSize - TagSize];

        foreach (var key in _ring)
        {
            try
            {
                using var aes = new AesGcm(EncryptionKey(key), TagSize);
                aes.Decrypt(
                    token.AsSpan(0, NonceSize),
                    token.AsSpan(NonceSize + TagSize),
                    token.AsSpan(NonceSize, TagSize),
                    content,
                    associated);

                return content;
            }
            catch (CryptographicException)
            {
                // Another key of the ring may have made it.
            }
        }

        throw new FormatException("The cursor cannot be decrypted.");
    }

    // The length of the purpose first: two different pairs never make the same text.
    private static byte[] Associated(string purpose, string binding)
        => Encoding.UTF8.GetBytes($"{purpose.Length}:{purpose}{binding}");

    // The key of the signature is not used for the encryption itself.
    private static byte[] EncryptionKey(byte[] key)
        => HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 32, info: "athena-cursor-encryption-v1"u8.ToArray());
}
