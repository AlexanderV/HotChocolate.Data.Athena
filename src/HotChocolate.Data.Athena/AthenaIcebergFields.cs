using HotChocolate.Types;

namespace HotChocolate.Data.Athena;

/// <summary>
/// The fields of the metadata tables of an Iceberg table (SRC-16): <c>ordersSnapshots(where, order, skip, take)</c> reads
/// <c>"orders$snapshots"</c> and so on.
/// </summary>
internal static class AthenaIcebergFields
{
    public static readonly AthenaIcebergMetadata[] Kinds = [.. Enum.GetValues<AthenaIcebergMetadata>().Where(k => k is not (AthenaIcebergMetadata.None or AthenaIcebergMetadata.All))];

    public static void Configure(IObjectTypeDescriptor descriptor, AthenaEntityRegistration registration)
    {
        var requested = registration.Options.IcebergMetadata;

        if (requested.HasFlag(AthenaIcebergMetadata.Snapshots))
        {
            Add<AthenaIcebergSnapshot>(descriptor, registration, AthenaIcebergMetadata.Snapshots, "snapshots");
        }

        if (requested.HasFlag(AthenaIcebergMetadata.History))
        {
            Add<AthenaIcebergHistory>(descriptor, registration, AthenaIcebergMetadata.History, "history");
        }

        if (requested.HasFlag(AthenaIcebergMetadata.Manifests))
        {
            Add<AthenaIcebergManifest>(descriptor, registration, AthenaIcebergMetadata.Manifests, "manifests");
        }

        if (requested.HasFlag(AthenaIcebergMetadata.Files))
        {
            Add<AthenaIcebergFile>(descriptor, registration, AthenaIcebergMetadata.Files, "files");
        }

        if (requested.HasFlag(AthenaIcebergMetadata.Refs))
        {
            Add<AthenaIcebergRef>(descriptor, registration, AthenaIcebergMetadata.Refs, "refs");
        }
    }

    private static void Add<TMeta>(IObjectTypeDescriptor descriptor, AthenaEntityRegistration registration, AthenaIcebergMetadata kind, string suffix)
        where TMeta : class, new()
    {
        var table = registration.Table.Metadata(suffix);

        var field = descriptor.Field(registration.Name + kind)
            .Description($"The table `{registration.Table.Name}${suffix}` of the Iceberg table.")
            .Type<NonNullType<ListType<NonNullType<ObjectType<TMeta>>>>>();

        AthenaArgumentFields.Add(field, AthenaArguments.Paging);
        field.UseFiltering<TMeta>().UseSorting<TMeta>();

        field.Resolve(async context => await context.AthenaQuery<TMeta>(table).ToListAsync(context.RequestAborted));
    }
}
