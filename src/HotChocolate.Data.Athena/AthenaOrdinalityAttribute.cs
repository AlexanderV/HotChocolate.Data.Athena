namespace HotChocolate.Data.Athena;

/// <summary>
/// Marks the property of an entity that holds the position of the element of its unnested array (SRC-23): the entity
/// has a property with <see cref="AthenaUnnestAttribute"/>, and the rows are read with
/// <c>UNNEST (array) WITH ORDINALITY</c>. The position is a <c>bigint</c> that counts from 1 in the order of the array.
/// </summary>
/// <example>
/// <code>
/// public class PlaylistSong
/// {
///     public string Id { get; set; } = "";
///
///     [AthenaUnnest("songs")]
///     public string? Song { get; set; }
///
///     [AthenaOrdinality]
///     public long Position { get; set; }
/// }
///
/// context.AthenaQuery&lt;PlaylistSong&gt;("playlists");   // SELECT "id", "athena_e" AS "song", "athena_o" AS "position" FROM "playlists" CROSS JOIN UNNEST ("songs") WITH ORDINALITY ...
/// </code>
/// </example>
/// <remarks>
/// The property filters, sorts, groups and is read like any other column of the entity; the permissions and the masks of
/// the property decide who may see it. With <see cref="AthenaUnnestAttribute.KeepEmpty"/> a row whose array is empty or
/// <c>NULL</c> has the position <c>NULL</c>, so the property is <c>long?</c>. An entity without this attribute is read
/// without the position, as before. One property per entity, of type <c>long</c> or <c>long?</c>; it cannot have an
/// expression, a converter or a partition of its own. An entity with a key and a position can be read in cursor pages:
/// the key of the pages is the key of the entity and the position.
/// </remarks>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AthenaOrdinalityAttribute : Attribute
{
}
