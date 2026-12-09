using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;

namespace HotChocolate.Data.Athena;

/// <summary>What a field made by <see cref="AthenaFieldExtensions.UseAthena{T}(IObjectFieldDescriptor, Action{AthenaFieldOptions}?)"/> returns.</summary>
public enum AthenaFieldKind
{
    /// <summary>A list: <c>[T!]!</c> with <c>skip</c> and <c>take</c> as arguments.</summary>
    List,

    /// <summary>A page with an offset: <c>items</c>, <c>pageInfo</c>, <c>totalCount</c>.</summary>
    Page,

    /// <summary>A connection with cursors: <c>edges</c>, <c>nodes</c>, <c>pageInfo</c>, <c>totalCount</c>.</summary>
    Connection
}

/// <summary>
/// What <see cref="AthenaFieldExtensions.UseAthena{T}(IObjectFieldDescriptor, Action{AthenaFieldOptions}?)"/> puts on a field.
/// The same properties are those of <see cref="AthenaEntityOptions"/> for the fields <c>AddAthenaEntity&lt;T&gt;</c> generates.
/// </summary>
public class AthenaFieldOptions
{
    /// <summary>
    /// What the field returns. A field with a resolver of yours returns what the resolver returns (a list, a
    /// <c>CollectionSegment&lt;T&gt;</c> or a <c>Connection&lt;T&gt;</c>): name the matching kind, or the paging is not added.
    /// </summary>
    public AthenaFieldKind Kind { get; set; }

    /// <summary>
    /// The arguments of the field (<c>skip</c>, <c>take</c>, <c>distinct</c>, <c>asOf</c>, <c>asOfVersion</c>, <c>sample</c>,
    /// <c>fullScan</c>); a page and a connection bring their own paging arguments. What the client may do with them is
    /// <see cref="AthenaOptions.Arguments"/> and the settings of the entity.
    /// </summary>
    public AthenaArguments Arguments { get; set; } = AthenaArguments.Paging | AthenaArguments.Distinct;

    /// <summary>The field has the <c>where</c> argument.</summary>
    public bool Filtering { get; set; } = true;

    /// <summary>
    /// The <c>where</c> cannot be left out and has to restrict the required partition columns (GQL-12), see
    /// <see cref="AthenaRequiredFilterInputType{T}"/>.
    /// </summary>
    public bool RequiredFiltering { get; set; }

    /// <summary>The field has the <c>order</c> argument.</summary>
    public bool Sorting { get; set; } = true;

    /// <summary>A page and a connection can be asked for <c>totalCount</c>.</summary>
    public bool TotalCount { get; set; } = true;

    /// <summary>A connection has <c>last</c> and <c>before</c>.</summary>
    public bool BackwardPaging { get; set; } = true;
}

/// <summary>Puts what an Athena field needs on a field of a type built in code.</summary>
public static class AthenaFieldExtensions
{
    /// <summary>
    /// Gives a field you resolve yourself the arguments, the filter, the order and the paging of an Athena field, in the order
    /// Hot Chocolate wants them: the same as <c>[UseAthenaArguments]</c>, <c>[UsePaging]</c>, <c>[UseFiltering]</c> and
    /// <c>[UseSorting]</c> on a method. The resolver returns <c>context.AthenaQuery&lt;T&gt;(table)</c> (or the page, or the
    /// connection, <see cref="AthenaFieldOptions.Kind"/>). A field made so is not touched by
    /// <c>AddAthenaDefaults()</c>.
    /// </summary>
    /// <param name="field">The field.</param>
    /// <param name="configure">Chooses the arguments and the kind.</param>
    public static IObjectFieldDescriptor UseAthena<T>(
        this IObjectFieldDescriptor field,
        Action<AthenaFieldOptions>? configure = null)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(field);

        var options = new AthenaFieldOptions();
        configure?.Invoke(options);

        AthenaFieldBuilder.Apply<T>(field, options, null);
        return field;
    }

    /// <summary>
    /// The same, and the field is resolved by the library: it reads <paramref name="table"/> with <typeparamref name="T"/>,
    /// as <c>AddAthenaEntity&lt;T&gt;</c> does, and has the type <c>[T!]!</c>, the page or the connection of
    /// <see cref="AthenaFieldOptions.Kind"/>. Every rule of the library works on it: column authorization, masks, row
    /// filters, the partition check and the limits.
    /// </summary>
    /// <param name="field">The field.</param>
    /// <param name="table">The table to read.</param>
    /// <param name="configure">Chooses the arguments and the kind.</param>
    public static IObjectFieldDescriptor UseAthena<T>(
        this IObjectFieldDescriptor field,
        AthenaTable table,
        Action<AthenaFieldOptions>? configure = null)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(field);

        var options = new AthenaFieldOptions();
        configure?.Invoke(options);

        AthenaFieldBuilder.Apply<T>(field, options, table);
        return field;
    }
}

/// <summary>
/// Tells <c>AddAthenaDefaults()</c> that the field has been shaped by the library already, and the weights of the cost analysis
/// (HC-04) which entity and which table the field reads, when the schema knows it.
/// </summary>
internal sealed record AthenaFieldShape(Type Entity, AthenaTable? Table);

internal static class AthenaFieldBuilder
{
    public static void Apply<T>(IObjectFieldDescriptor field, AthenaFieldOptions options, AthenaTable? table)
        where T : class
    {
        var node = SchemaTypeOf(typeof(T));

        switch (options.Kind)
        {
            case AthenaFieldKind.List:
                if (table is not null)
                {
                    field.Type(typeof(NonNullType<>).MakeGenericType(
                        typeof(ListType<>).MakeGenericType(typeof(NonNullType<>).MakeGenericType(node))));
                }

                AthenaArgumentFields.Add(field, options.Arguments);
                break;

            case AthenaFieldKind.Page:
                // The page and the connection bring their own skip and take.
                field.UseOffsetPaging(node, options: new PagingOptions { IncludeTotalCount = options.TotalCount });
                AthenaArgumentFields.Add(field, options.Arguments & ~AthenaArguments.Paging);
                break;

            case AthenaFieldKind.Connection:
                field.UsePaging(node, options: new PagingOptions
                {
                    IncludeTotalCount = options.TotalCount,
                    AllowBackwardPagination = options.BackwardPaging
                });
                AthenaArgumentFields.Add(field, options.Arguments & ~AthenaArguments.Paging);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(options), options.Kind, "Unknown kind of an Athena field.");
        }

        Decorate<T>(field, options);

        if (table is { } source)
        {
            Resolve<T>(field, options.Kind, source);
        }

        field.Extend().Configuration.Features.Set(new AthenaFieldShape(typeof(T), table));
    }

    // where and order; the order of the middleware is paging, filtering, sorting like on the attributes.
    public static void Decorate<T>(IObjectFieldDescriptor field, AthenaFieldOptions options)
        where T : class
    {
        if (options.RequiredFiltering)
        {
            field.UseFiltering<AthenaRequiredFilterInputType<T>>();
        }
        else if (options.Filtering)
        {
            field.UseFiltering<T>();
        }

        if (options.Sorting)
        {
            field.UseSorting<T>();
        }
    }

    public static void Resolve<T>(IObjectFieldDescriptor field, AthenaFieldKind kind, AthenaTable table)
        where T : class
    {
        switch (kind)
        {
            // A list is read to the end here: the field cannot hand an executable to the middleware of the type.
            case AthenaFieldKind.List:
                field.Resolve(async context => await context.AthenaQuery<T>(table).ToListAsync(context.RequestAborted));
                break;

            case AthenaFieldKind.Page:
                field.Resolve(async context => await context.AthenaQuery<T>(table).ToCollectionSegmentAsync(context, context.RequestAborted));
                break;

            default:
                field.Resolve(async context => await context.AthenaQuery<T>(table).ToConnectionAsync(context, context.RequestAborted));
                break;
        }
    }

    // A type whose rows are of subtypes (GQL-10) is an interface or a union in the schema, as Hot Chocolate was told.
    public static Type SchemaTypeOf(Type entity)
        => (AthenaHierarchy.For(entity) is { IsPolymorphic: true }
            ? entity.IsDefined(typeof(UnionTypeAttribute), inherit: false) ? typeof(UnionType<>) : typeof(InterfaceType<>)
            : typeof(ObjectType<>)).MakeGenericType(entity);
}
