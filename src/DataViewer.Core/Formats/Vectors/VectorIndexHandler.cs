using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using DataViewer.Core.Formats.Columnar;
using DataViewer.Core.Memory;
using DataViewer.Core.Models;

namespace DataViewer.Core.Formats.Vectors;

/// <summary>
/// Native binary header inspector for FAISS (.index/.faiss), HNSWlib (.bin), Annoy (.ann),
/// and embedded Vector DB folders (Chroma, Qdrant).
/// </summary>
public sealed class VectorIndexHandler : IDataFileSession
{
    private readonly MappedFileWindow? _mapped;
    private readonly SqliteHandler? _sqliteDelegate;
    private readonly List<TreeNodeItem> _props = new();
    private readonly List<FileInfo> _dirFiles = new();

    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => _sqliteDelegate?.HasUnsavedChanges ?? false;

    public VectorIndexHandler(string path, DetectedFormat format)
    {
        var sw = Stopwatch.StartNew();

        if (Directory.Exists(path))
        {
            _dirFiles.AddRange(new DirectoryInfo(path).GetFiles("*", SearchOption.AllDirectories));
            string chromaDb = Path.Combine(path, "chroma.sqlite3");
            if (File.Exists(chromaDb))
                _sqliteDelegate = new SqliteHandler(chromaDb, "ChromaDB Folder (chroma.sqlite3 + HNSW)");

            sw.Stop();
            Summary = new FileSummary(
                Path: path,
                FormatName: format == DetectedFormat.ChromaFolder ? "Chroma Vector DB Folder" : "Qdrant / Vector DB Folder",
                Category: DataCategory.VectorIndexesAndDbs,
                PreferredLayout: ViewLayoutKind.TabularGrid,
                FileSizeBytes: _dirFiles.Sum(f => f.Length),
                ParseTimeMs: sw.Elapsed.TotalMilliseconds,
                IsReadOnly: _sqliteDelegate is null,
                SummaryText: $"Folder Files: {_dirFiles.Count} | {(_sqliteDelegate is not null ? "Chroma SQLite Active" : "Segment Inspector")}",
                SupportsSql: _sqliteDelegate is not null
            );
            return;
        }

        _mapped = new MappedFileWindow(path);
        Span<byte> h = stackalloc byte[64];
        int read = _mapped.ReadBytes(0, h);
        var span = h[..read];

        string fmtName = format switch
        {
            DetectedFormat.FaissIndex => ParseFaissHeader(span),
            DetectedFormat.HnswlibBin => ParseHnswlibHeader(span),
            DetectedFormat.AnnoyIndex => ParseAnnoyHeader(span),
            _ => "Vector Index"
        };

        sw.Stop();
        Summary = new FileSummary(
            Path: path,
            FormatName: fmtName,
            Category: DataCategory.VectorIndexesAndDbs,
            PreferredLayout: ViewLayoutKind.TreeAndProperties,
            FileSizeBytes: _mapped.Length,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: true,
            SummaryText: string.Join(" | ", _props.Take(4).Select(p => $"{p.Key}={p.Value}"))
        );
    }

    private string ParseFaissHeader(ReadOnlySpan<byte> h)
    {
        if (h.Length >= 17)
        {
            string fourcc = Encoding.ASCII.GetString(h[..4]);
            int d = BinaryPrimitives.ReadInt32LittleEndian(h.Slice(4, 4));
            long ntotal = BinaryPrimitives.ReadInt64LittleEndian(h.Slice(8, 8));
            _props.Add(new TreeNodeItem { Key = "FourCC", Value = fourcc, TypeName = "char[4]" });
            _props.Add(new TreeNodeItem { Key = "Dimension (d)", Value = d.ToString(), TypeName = "int32" });
            _props.Add(new TreeNodeItem { Key = "Total Vectors (ntotal)", Value = ntotal.ToString("N0"), TypeName = "int64" });
        }
        return "FAISS Index (.index/.faiss)";
    }

    private string ParseHnswlibHeader(ReadOnlySpan<byte> h)
    {
        if (h.Length >= 48)
        {
            ulong offsetLevel0 = BinaryPrimitives.ReadUInt64LittleEndian(h[..8]);
            ulong maxElements = BinaryPrimitives.ReadUInt64LittleEndian(h.Slice(8, 8));
            ulong curElements = BinaryPrimitives.ReadUInt64LittleEndian(h.Slice(16, 8));
            ulong sizeDataPerElem = BinaryPrimitives.ReadUInt64LittleEndian(h.Slice(24, 8));
            ulong labelOffset = BinaryPrimitives.ReadUInt64LittleEndian(h.Slice(32, 8));
            ulong offsetData = BinaryPrimitives.ReadUInt64LittleEndian(h.Slice(40, 8));

            _props.Add(new TreeNodeItem { Key = "max_elements", Value = maxElements.ToString("N0"), TypeName = "size_t" });
            _props.Add(new TreeNodeItem { Key = "cur_element_count", Value = curElements.ToString("N0"), TypeName = "size_t" });
            _props.Add(new TreeNodeItem { Key = "size_data_per_element", Value = sizeDataPerElem.ToString("N0"), TypeName = "size_t" });
            _props.Add(new TreeNodeItem { Key = "offsetLevel0", Value = offsetLevel0.ToString(), TypeName = "size_t" });
            _props.Add(new TreeNodeItem { Key = "label_offset", Value = labelOffset.ToString(), TypeName = "size_t" });
            _props.Add(new TreeNodeItem { Key = "offsetData", Value = offsetData.ToString(), TypeName = "size_t" });
        }
        return "HNSWlib Index (.bin)";
    }

    private string ParseAnnoyHeader(ReadOnlySpan<byte> h)
    {
        if (h.Length >= 16)
        {
            _props.Add(new TreeNodeItem { Key = "FileSizeBytes", Value = _mapped!.Length.ToString("N0"), TypeName = "int64" });
            _props.Add(new TreeNodeItem { Key = "HeaderPreviewHex", Value = BitConverter.ToString(h[..16].ToArray()), TypeName = "bytes" });
        }
        return "Annoy Index (.ann)";
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
    {
        if (_sqliteDelegate is not null)
            return _sqliteDelegate.GetEntriesAsync(ct);

        if (_dirFiles.Count > 0)
            return Task.FromResult<IReadOnlyList<DataEntryInfo>>(new[] { new DataEntryInfo("files", "Vector DB Folder Files", "Directory", _dirFiles.Count, _dirFiles.Sum(f => f.Length)) });

        return Task.FromResult<IReadOnlyList<DataEntryInfo>>(new[] { new DataEntryInfo("header", "Index Header & Metadata", "Binary", _props.Count, _mapped?.Length ?? 0) });
    }

    public Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        if (_sqliteDelegate is not null)
            return _sqliteDelegate.ReadPageAsync(entryId, startRow, rowCount, ct);

        if (_dirFiles.Count > 0)
        {
            var cols = new List<ColumnSchema> { new("#", "int64", false), new("File", "string", false), new("Bytes", "int64", false) };
            int actual = (int)Math.Max(0, Math.Min(rowCount, _dirFiles.Count - startRow));
            var rows = new List<object?[]>(actual);
            for (int i = 0; i < actual; i++)
                rows.Add(new object?[] { startRow + i, _dirFiles[(int)startRow + i].Name, _dirFiles[(int)startRow + i].Length });
            return Task.FromResult(new TabularPage { TotalRows = _dirFiles.Count, StartRow = startRow, Columns = cols, Rows = rows });
        }

        var pCols = new List<ColumnSchema> { new("Property", "string", false), new("Type", "string", false), new("Value", "string", false) };
        var pRows = _props.Select(p => new object?[] { p.Key, p.TypeName, p.Value }).ToList();
        return Task.FromResult(new TabularPage { TotalRows = pRows.Count, StartRow = 0, Columns = pCols, Rows = pRows });
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
        => _sqliteDelegate is not null ? _sqliteDelegate.ReadTreeAsync(entryId, ct) : Task.FromResult<IReadOnlyList<TreeNodeItem>>(_props);

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default)
        => _sqliteDelegate is not null ? _sqliteDelegate.ApplyEditAsync(edit, ct) : Task.CompletedTask;

    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default)
        => _sqliteDelegate is not null ? _sqliteDelegate.ExecuteQueryAsync(query, ct) : throw new NotSupportedException();

    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default)
        => throw new NotSupportedException();

    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default)
        => _sqliteDelegate is not null ? _sqliteDelegate.SaveAsync(targetPath, ct) : Task.CompletedTask;

    public void Dispose()
    {
        _mapped?.Dispose();
        _sqliteDelegate?.Dispose();
    }
}
