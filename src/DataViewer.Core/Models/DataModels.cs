namespace DataViewer.Core.Models;

public enum DataCategory
{
    ArraysAndTensors,
    ColumnarAndDatabases,
    ModelWeightsAndGraphs,
    VectorIndexesAndDbs,
    GraphAndSparseBinaries,
    RawBinary
}

public enum ViewLayoutKind
{
    MatrixOrTensor,
    TabularGrid,
    TreeAndProperties,
    VectorCollection,
    SparseEdges,
    HexOnly
}

public sealed record DataEntryInfo(
    string Id,
    string Name,
    string TypeInfo,
    long? ElementCount,
    long ByteSize,
    string? ShapeText = null,
    string? ExtraInfo = null);

public sealed record ColumnSchema(
    string Name,
    string DataType,
    bool IsEditable = true);

public sealed class TabularPage
{
    public long TotalRows { get; init; }
    public long StartRow { get; init; }
    public IReadOnlyList<ColumnSchema> Columns { get; init; } = Array.Empty<ColumnSchema>();
    public List<object?[]> Rows { get; init; } = new();
    public string? PageNote { get; init; }
}

public sealed class TreeNodeItem
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public string TypeName { get; set; } = string.Empty;
    public bool IsEditable { get; set; }
    public string? NodePath { get; set; }
    public List<TreeNodeItem> Children { get; } = new();
}

public sealed record CellEdit(
    string EntryId,
    long Row,
    int Column,
    object? OldValue,
    object? NewValue);

public sealed record VectorSearchHit(
    long VectorIndex,
    float Score,
    string Preview);

public sealed record FileSummary(
    string Path,
    string FormatName,
    DataCategory Category,
    ViewLayoutKind PreferredLayout,
    long FileSizeBytes,
    double ParseTimeMs,
    bool IsReadOnly,
    string? SummaryText,
    bool SupportsSql = false,
    bool SupportsVectorSearch = false);

/// <summary>
/// Unified session interface for any opened file or database folder.
/// All heavy reads are section-wise / paged so huge files never hang the UI.
/// </summary>
public interface IDataFileSession : IDisposable
{
    FileSummary Summary { get; }
    bool HasUnsavedChanges { get; }

    /// <summary>
    /// Lists sub-entries (datasets in .npz/.h5, tables in .sqlite, tensors in .safetensors/.pt, etc.).
    /// </summary>
    Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default);

    /// <summary>
    /// Loads a section/page of rows for a given entry without loading the entire file into RAM.
    /// </summary>
    Task<TabularPage> ReadPageAsync(
        string entryId,
        long startRow,
        int rowCount,
        CancellationToken ct = default);

    /// <summary>
    /// Loads hierarchical tree metadata (for ONNX/PB graphs, Pickle/Joblib, HDF5 attributes, etc.).
    /// </summary>
    Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(
        string entryId,
        CancellationToken ct = default);

    /// <summary>
    /// Records an edit in memory (applied atomically on SaveAsync).
    /// </summary>
    Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default);

    /// <summary>
    /// Optional SQL query execution (for SQLite, Parquet/DuckDB, etc.).
    /// </summary>
    Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default);

    /// <summary>
    /// Optional vector similarity search (for .fvecs/.ivecs/.bvecs, FAISS, HNSWlib, Annoy).
    /// </summary>
    Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(
        string entryId,
        float[] queryVector,
        int topK,
        bool cosine = true,
        CancellationToken ct = default);

    /// <summary>
    /// Saves all pending edits atomically to the target path (or in-place if targetPath is null).
    /// </summary>
    Task SaveAsync(string? targetPath = null, CancellationToken ct = default);
}
