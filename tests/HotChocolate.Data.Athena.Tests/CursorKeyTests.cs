using System.Text;
using System.Text.Json;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using Microsoft.Extensions.Configuration;

namespace HotChocolate.Data.Athena.Tests;

// SEC-13: the content of a cursor is hidden; SEC-18: the key of the signature is replaced without invalidating the cursors.
public class CursorKeyTests
{
    private static readonly AthenaEntityMap s_map = AthenaEntityMap.For<Reading>();
    private static readonly byte[] s_old = Encoding.UTF8.GetBytes("old-key-0123456789abcdef01234567");
    private static readonly byte[] s_new = Encoding.UTF8.GetBytes("new-key-0123456789abcdef01234567");

    private static AthenaSortItem[] OrderBy => [new(s_map.GetColumn((Reading r) => r.Label), Descending: false), new(s_map.GetColumn((Reading r) => r.Id), Descending: false)];

    private static readonly Reading s_row = new() { Id = "r-1", Label = "confidential-label" };

    // ---- SEC-18: the ring of keys

    [Fact]
    public void A_cursor_of_the_old_key_is_accepted_while_the_old_key_is_still_in_the_list()
    {
        var cursor = AthenaCursor.Encode(s_row, OrderBy, new AthenaCursorKeys(s_old), "b");

        var values = AthenaCursor.Decode(cursor, OrderBy, new AthenaCursorKeys(s_new, previous: [s_old]), "b");

        Assert.Equal(["confidential-label", "r-1"], values);
    }

    [Fact]
    public void A_cursor_of_the_old_key_is_refused_once_the_key_is_gone()
    {
        var cursor = AthenaCursor.Encode(s_row, OrderBy, new AthenaCursorKeys(s_old), "b");

        var error = Assert.ThrowsAny<GraphQLException>(() => AthenaCursor.Decode(cursor, OrderBy, new AthenaCursorKeys(s_new), "b"));

        Assert.Equal(AthenaErrorCodes.InvalidCursor, error.Errors[0].Code);
    }

    [Fact]
    public void The_first_key_signs_and_a_new_cursor_is_not_valid_for_the_old_key_alone()
    {
        var cursor = AthenaCursor.Encode(s_row, OrderBy, new AthenaCursorKeys(s_new, previous: [s_old]), "b");

        Assert.ThrowsAny<GraphQLException>(() => AthenaCursor.Decode(cursor, OrderBy, new AthenaCursorKeys(s_old), "b"));
        Assert.Equal(["confidential-label", "r-1"], AthenaCursor.Decode(cursor, OrderBy, new AthenaCursorKeys(s_new), "b"));
    }

    [Fact]
    public void The_binding_still_decides_with_any_key_of_the_list()
    {
        var cursor = AthenaCursor.Encode(s_row, OrderBy, new AthenaCursorKeys(s_old), "b");

        Assert.ThrowsAny<GraphQLException>(() => AthenaCursor.Decode(cursor, OrderBy, new AthenaCursorKeys(s_new, previous: [s_old]), "other"));
    }

    [Fact]
    public void A_cursor_made_before_the_ring_existed_is_still_valid()
    {
        // The format of the signature is the one of SEC-08: a key alone, as a byte array.
        var cursor = AthenaCursor.Encode(s_row, OrderBy, s_old, "b");

        Assert.Contains('.', cursor);
        Assert.Equal(["confidential-label", "r-1"], AthenaCursor.Decode(cursor, OrderBy, s_old, "b"));
    }

    [Fact]
    public void A_cursor_signed_the_way_it_was_before_the_ring_is_accepted()
    {
        // The signature as SEC-08 made it: HMAC-SHA256 of "payload\nbinding".
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("""["confidential-label","r-1"]"""));
        var signature = Convert.ToBase64String(System.Security.Cryptography.HMACSHA256.HashData(s_old, Encoding.UTF8.GetBytes($"{payload}\nb")));

        Assert.Equal(["confidential-label", "r-1"], AthenaCursor.Decode($"{payload}.{signature}", OrderBy, new AthenaCursorKeys(s_new, previous: [s_old]), "b"));
        Assert.Equal($"{payload}.{signature}", AthenaCursor.Encode(s_row, OrderBy, s_old, "b"));
    }

    // ---- SEC-13: encryption

    [Fact]
    public void A_signed_cursor_shows_its_values()
    {
        var cursor = AthenaCursor.Encode(s_row, OrderBy, new AthenaCursorKeys(s_old), "b");

        Assert.Contains("confidential-label", Readable(cursor));
    }

    [Fact]
    public void An_encrypted_cursor_does_not_show_its_values()
    {
        var cursor = AthenaCursor.Encode(s_row, OrderBy, new AthenaCursorKeys(s_old, encrypt: true), "b");

        Assert.DoesNotContain("confidential", Readable(cursor));
        Assert.DoesNotContain("r-1", Readable(cursor));
        Assert.DoesNotContain('.', cursor);
        Assert.Equal(["confidential-label", "r-1"], AthenaCursor.Decode(cursor, OrderBy, new AthenaCursorKeys(s_old, encrypt: true), "b"));
    }

    [Fact]
    public void An_encrypted_cursor_differs_every_time_for_the_same_row()
    {
        var keys = new AthenaCursorKeys(s_old, encrypt: true);

        Assert.NotEqual(AthenaCursor.Encode(s_row, OrderBy, keys, "b"), AthenaCursor.Encode(s_row, OrderBy, keys, "b"));
    }

    [Fact]
    public void An_encrypted_cursor_is_for_the_binding_it_was_issued_for()
    {
        var keys = new AthenaCursorKeys(s_old, encrypt: true);
        var cursor = AthenaCursor.Encode(s_row, OrderBy, keys, "b");

        Assert.ThrowsAny<GraphQLException>(() => AthenaCursor.Decode(cursor, OrderBy, keys, "other"));
    }

    [Fact]
    public void A_changed_encrypted_cursor_is_refused()
    {
        var keys = new AthenaCursorKeys(s_old, encrypt: true);
        var cursor = AthenaCursor.Encode(s_row, OrderBy, keys, "b");
        var bytes = Convert.FromBase64String(cursor);
        bytes[^1] ^= 1;

        var error = Assert.ThrowsAny<GraphQLException>(() => AthenaCursor.Decode(Convert.ToBase64String(bytes), OrderBy, keys, "b"));

        Assert.Equal(AthenaErrorCodes.InvalidCursor, error.Errors[0].Code);
    }

    [Fact]
    public void An_encrypted_cursor_follows_the_key_through_the_ring()
    {
        var cursor = AthenaCursor.Encode(s_row, OrderBy, new AthenaCursorKeys(s_old, encrypt: true), "b");

        Assert.Equal(
            ["confidential-label", "r-1"],
            AthenaCursor.Decode(cursor, OrderBy, new AthenaCursorKeys(s_new, previous: [s_old], encrypt: true), "b"));
        Assert.ThrowsAny<GraphQLException>(() => AthenaCursor.Decode(cursor, OrderBy, new AthenaCursorKeys(s_new, encrypt: true), "b"));
    }

    [Fact]
    public void Turning_encryption_on_or_off_keeps_the_cursors_that_were_issued()
    {
        var signed = AthenaCursor.Encode(s_row, OrderBy, new AthenaCursorKeys(s_old), "b");
        var encrypted = AthenaCursor.Encode(s_row, OrderBy, new AthenaCursorKeys(s_old, encrypt: true), "b");

        Assert.Equal(["confidential-label", "r-1"], AthenaCursor.Decode(signed, OrderBy, new AthenaCursorKeys(s_old, encrypt: true), "b"));
        Assert.Equal(["confidential-label", "r-1"], AthenaCursor.Decode(encrypted, OrderBy, new AthenaCursorKeys(s_old), "b"));
    }

    [Fact]
    public void A_cursor_a_client_made_up_is_not_accepted_by_encryption()
    {
        var plain = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new[] { "x", "y" }));

        Assert.ThrowsAny<GraphQLException>(() => AthenaCursor.Decode(plain, OrderBy, new AthenaCursorKeys(s_old, encrypt: true), "b"));
    }

    [Fact]
    public void Stored_result_cursors_follow_the_same_rules()
    {
        var position = new AthenaStoredResultCursor("q-secret-1", "token-secret", 10, 3, 1_700_000_000);

        var encrypted = position.Encode(new AthenaCursorKeys(s_old, encrypt: true), "b");
        var signed = position.Encode(new AthenaCursorKeys(s_old), "b");

        Assert.DoesNotContain("q-secret-1", Readable(encrypted));
        Assert.Equal(position, AthenaStoredResultCursor.Decode(encrypted, new AthenaCursorKeys(s_new, previous: [s_old]), "b"));
        Assert.Equal(position, AthenaStoredResultCursor.Decode(signed, new AthenaCursorKeys(s_new, previous: [s_old]), "b"));
        Assert.ThrowsAny<GraphQLException>(() => AthenaStoredResultCursor.Decode(encrypted, new AthenaCursorKeys(s_new), "b"));
    }

    [Fact]
    public void A_keyset_cursor_is_not_taken_for_a_stored_result_cursor()
    {
        var keys = new AthenaCursorKeys(s_old, encrypt: true);
        var keyset = AthenaCursor.Encode(s_row, OrderBy, keys, "b");

        Assert.ThrowsAny<GraphQLException>(() => AthenaStoredResultCursor.Decode(keyset, keys, "b"));
    }

    // ---- the options

    [Fact]
    public void The_options_make_the_ring_from_the_current_key_and_the_retired_ones()
    {
        var options = new AthenaOptions { CursorSigningKey = s_new, PreviousCursorSigningKeys = { s_old }, EncryptCursors = true };

        var cursor = AthenaCursor.Encode(s_row, OrderBy, new AthenaCursorKeys(s_old), "b");

        Assert.Equal(["confidential-label", "r-1"], AthenaCursor.Decode(cursor, OrderBy, options.CursorKeys, "b"));
        Assert.DoesNotContain("confidential", Readable(AthenaCursor.Encode(s_row, OrderBy, options.CursorKeys, "b")));
    }

    [Fact]
    public void Without_a_key_there_is_no_ring()
        => Assert.Null(new AthenaOptions().CursorKeys);

    [Fact]
    public void Encryption_without_a_key_stops_the_start_of_the_host()
    {
        var result = new AthenaOptionsValidator().Validate(null, new AthenaOptions { EncryptCursors = true });

        Assert.True(result.Failed);
        Assert.Contains("EncryptCursors", result.FailureMessage);
    }

    [Fact]
    public void Retired_keys_without_a_current_key_stop_the_start_of_the_host()
    {
        var result = new AthenaOptionsValidator().Validate(null, new AthenaOptions { PreviousCursorSigningKeys = { s_old } });

        Assert.True(result.Failed);
        Assert.Contains("PreviousCursorSigningKeys", result.FailureMessage);
    }

    [Fact]
    public void An_empty_retired_key_stops_the_start_of_the_host()
    {
        var result = new AthenaOptionsValidator().Validate(null, new AthenaOptions { CursorSigningKey = s_new, PreviousCursorSigningKeys = { Array.Empty<byte>() } });

        Assert.True(result.Failed);
        Assert.Contains("PreviousCursorSigningKeys[0]", result.FailureMessage);
    }

    [Fact]
    public void A_valid_ring_passes_the_validation()
        => Assert.True(new AthenaOptionsValidator().Validate(null, new AthenaOptions { CursorSigningKey = s_new, PreviousCursorSigningKeys = { s_old }, EncryptCursors = true }).Succeeded);

    [Fact]
    public void The_keys_are_read_from_the_configuration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Athena:CursorSigningKey"] = Convert.ToBase64String(s_new),
                ["Athena:PreviousCursorSigningKeys:0"] = Convert.ToBase64String(s_old),
                ["Athena:EncryptCursors"] = "true"
            })
            .Build();

        var options = new AthenaOptions();
        configuration.GetSection("Athena").Bind(options);

        Assert.Equal(s_new, options.CursorSigningKey);
        Assert.Equal([s_old], options.PreviousCursorSigningKeys);
        Assert.True(options.EncryptCursors);
    }

    // The part before the signature, as a client could read it.
    private static string Readable(string cursor)
    {
        var part = cursor.Contains('.') ? cursor[..cursor.IndexOf('.')] : cursor;

        return Encoding.Latin1.GetString(Convert.FromBase64String(part));
    }

    public class Reading
    {
        public string Id { get; set; } = string.Empty;

        public string Label { get; set; } = string.Empty;
    }
}
