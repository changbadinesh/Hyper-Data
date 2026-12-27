using System.Diagnostics;
using DataViewer.Core.Models;

namespace DataViewer.Core.Formats.Columnar;

/// <summary>
/// Lance dataset folder (.lance / _versions) inspector.
/// Enumerates manifest versions and .lance data fragments natively.
/// </summary>
public sealed class LanceHandler : IDataFileSession
{
    private readonly string _dir;
    private readonly List<FileInfo> _files = new();

    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => false;

    public LanceHandler(string dir)
    {
        var sw = Stopwatch.StartNew();
        _dir = dir;
        _files.AddRange(new DirectoryInfo(dir).GetFiles("*", SearchOption.AllDirectories));
        sw.Stop();

        long totalBytes = _files.Sum(f => f.Length);
        int manifests = _files.Count(f => f.Extension.Equals(".manifest", StringComparison.OrdinalIgnoreCase));
        int fragments = _files.Count(f => f.Extension.Equals(".lance", StringComparison.OrdinalIgnoreCase));

        Summary = new FileSummary(
            Path: dir,
            FormatName: "Lance Dataset Folder (.lance)",
            Category: DataCategory.ColumnarAndDatabases,
            PreferredLayout: ViewLayoutKind.TabularGrid,
            FileSizeBytes: totalBytes,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: true,
            SummaryText: $"Manifests: {manifests} | Data Fragments: {fragments} | Total Files: {_files.Count}"
        );
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DataEntryInfo>>(new[]
        {
            new DataEntryInfo("files", "Lance Files & Versions", "Directory", _files.Count, _files.Sum(f => f.Length))
        });

    public Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        var cols = new List<ColumnSchema>
        {
            new("#", "int64", false),
            new("Relative Path", "string", false),
            new("Extension", "string", false),
            new("Size (Bytes)", "int64", false),
            new("Last Modified", "string", false)
        };
        int actual = (int)Math.Max(0, Math.Min(rowCount, _files.Count - startRow));
        var rows = new List<object?[]>(actual);
        for (int i = 0; i < actual; i++)
        {
            var f = _files[(int)startRow + i];
            rows.Add(new object?[] { startRow + i, Path.GetRelativePath(_dir, f.FullName), f.Extension, f.Length, f.LastWriteTime.ToString("u") });
        }
        return Task.FromResult(new TabularPage { TotalRows = _files.Count, StartRow = startRow, Columns = cols, Rows = rows });
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<TreeNodeItem>>(_files.Take(200).Select(f => new TreeNodeItem { Key = f.Name, Value = $"{f.Length:N0} B", TypeName = f.Extension }).ToList());

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default) => Task.CompletedTask;
    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default) => throw new NotSupportedException();
    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default) => Task.CompletedTask;
    public void Dispose() { }
}
