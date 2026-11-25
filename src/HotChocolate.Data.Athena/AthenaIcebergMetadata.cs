namespace HotChocolate.Data.Athena;

/// <summary>
/// The metadata tables of an Iceberg table that <c>AddAthenaEntity&lt;T&gt;</c> can put on the query type as fields (SRC-16):
/// <c>"table$snapshots"</c> and the others. They hold how the table has changed and where its files are, for the people who run
/// it and for a client that chooses the version to read (<c>asOfVersion</c>).
/// </summary>
[Flags]
public enum AthenaIcebergMetadata
{
    None = 0,

    /// <summary><c>ordersSnapshots</c>: the snapshots with the moment each was committed (<see cref="AthenaIcebergSnapshot"/>).</summary>
    Snapshots = 1,

    /// <summary><c>ordersHistory</c>: which snapshot was the current one when (<see cref="AthenaIcebergHistory"/>).</summary>
    History = 2,

    /// <summary><c>ordersManifests</c>: the manifest files of the current snapshot (<see cref="AthenaIcebergManifest"/>).</summary>
    Manifests = 4,

    /// <summary><c>ordersFiles</c>: the data files of the current snapshot, with their sizes and row counts (<see cref="AthenaIcebergFile"/>).</summary>
    Files = 8,

    /// <summary><c>ordersRefs</c>: the branches and tags (<see cref="AthenaIcebergRef"/>). Athena does not document it; the engine of its own may not have it.</summary>
    Refs = 16,

    All = Snapshots | History | Manifests | Files | Refs
}

/// <summary>A row of <c>"table$snapshots"</c>: a version of the table that can be read with <c>asOfVersion</c>.</summary>
[AthenaSettings(ConsistentRead = false)]
public class AthenaIcebergSnapshot
{
    [AthenaColumn("committed_at")]
    public DateTimeOffset CommittedAt { get; set; }

    [AthenaColumn("snapshot_id")]
    public long SnapshotId { get; set; }

    [AthenaColumn("parent_id")]
    public long? ParentId { get; set; }

    /// <summary><c>append</c>, <c>overwrite</c>, <c>replace</c> or <c>delete</c>.</summary>
    public string? Operation { get; set; }

    [AthenaColumn("manifest_list")]
    public string? ManifestList { get; set; }

    /// <summary>What the writer counted: <c>added-records</c>, <c>total-records</c>, <c>total-data-files</c>, ...</summary>
    public Dictionary<string, string>? Summary { get; set; }
}

/// <summary>A row of <c>"table$history"</c>: a moment a snapshot became the current one.</summary>
[AthenaSettings(ConsistentRead = false)]
public class AthenaIcebergHistory
{
    [AthenaColumn("made_current_at")]
    public DateTimeOffset MadeCurrentAt { get; set; }

    [AthenaColumn("snapshot_id")]
    public long SnapshotId { get; set; }

    [AthenaColumn("parent_id")]
    public long? ParentId { get; set; }

    /// <summary>The snapshot is an ancestor of the current one; <c>false</c> for one that was rolled back.</summary>
    [AthenaColumn("is_current_ancestor")]
    public bool IsCurrentAncestor { get; set; }
}

/// <summary>A row of <c>"table$manifests"</c>.</summary>
[AthenaSettings(ConsistentRead = false)]
public class AthenaIcebergManifest
{
    public string? Path { get; set; }

    public long Length { get; set; }

    [AthenaColumn("partition_spec_id")]
    public int PartitionSpecId { get; set; }

    [AthenaColumn("added_snapshot_id")]
    public long AddedSnapshotId { get; set; }

    [AthenaColumn("added_data_files_count")]
    public int AddedDataFilesCount { get; set; }

    [AthenaColumn("existing_data_files_count")]
    public int ExistingDataFilesCount { get; set; }

    [AthenaColumn("deleted_data_files_count")]
    public int DeletedDataFilesCount { get; set; }
}

/// <summary>A row of <c>"table$files"</c>: a data file of the current snapshot. The columns of statistics per column are not read.</summary>
[AthenaSettings(ConsistentRead = false)]
public class AthenaIcebergFile
{
    /// <summary><c>0</c> data, <c>1</c> position deletes, <c>2</c> equality deletes.</summary>
    public int Content { get; set; }

    [AthenaColumn("file_path")]
    public string? FilePath { get; set; }

    [AthenaColumn("file_format")]
    public string? FileFormat { get; set; }

    [AthenaColumn("record_count")]
    public long RecordCount { get; set; }

    [AthenaColumn("file_size_in_bytes")]
    public long FileSizeInBytes { get; set; }
}

/// <summary>A row of <c>"table$refs"</c>: a branch or a tag.</summary>
[AthenaSettings(ConsistentRead = false)]
public class AthenaIcebergRef
{
    public string? Name { get; set; }

    /// <summary><c>BRANCH</c> or <c>TAG</c>.</summary>
    public string? Type { get; set; }

    [AthenaColumn("snapshot_id")]
    public long SnapshotId { get; set; }

    [AthenaColumn("max_reference_age_in_ms")]
    public long? MaxReferenceAgeInMs { get; set; }

    [AthenaColumn("min_snapshots_to_keep")]
    public int? MinSnapshotsToKeep { get; set; }

    [AthenaColumn("max_snapshot_age_in_ms")]
    public long? MaxSnapshotAgeInMs { get; set; }
}
