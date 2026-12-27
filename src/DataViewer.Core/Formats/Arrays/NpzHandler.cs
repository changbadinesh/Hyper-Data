using System.Diagnostics;
using System.IO.Compression;
using DataViewer.Core.Models;

namespace DataViewer.Core.Formats.Arrays;

/// <summary>
/// Handles both standard .npz archives and SciPy Sparse .npz (CSR/CSC/COO) matrices.
/// Loads individual entries on demand from the ZIP archive.
/// </summary>
public sealed class NpzHandler : IDataFileSession
{
    private readonly string _path;
    private readonly long _fileSize;
    private readonly bool _isSparse;
    private readonly List<DataEntryInfo> _entries = new();
    private readonly Dictionary<string, (NpyHeader Header, byte[] RawData)> _loadedArrays = new();
    private readonly Dictionary<(string Entry, long Row, int Col), object?> _edits = new();

    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => _edits.Count > 0;

    public NpzHandler(string path, bool isSparse)
    {
        var sw = Stopwatch.StartNew();
        _path = path;
        _isSparse = isSparse;
        _fileSize = new FileInfo(path).Length;

        using (var zip = ZipFile.OpenRead(path))
        {
            if (_isSparse)
            {
                _entries.Add(new DataEntryInfo(
                    Id: "__sparse_edges__",
                    Name: "Sparse Matrix (row, col, val)",
                    TypeInfo: "CSR/COO Edge View",
                    ElementCount: null,
                    ByteSize: _fileSize,
                    ShapeText: "Sparse"));
            }

            foreach (var entry in zip.Entries)
            {
                if (!entry.Name.EndsWith(".npy", StringComparison.OrdinalIgnoreCase))
                    continue;
                using var s = entry.Open();
                var header = NpyCodec.ReadHeader(s);
                string name = Path.GetFileNameWithoutExtension(entry.Name);
                _entries.Add(new DataEntryInfo(
                    Id: entry.FullName,
                    Name: name,
                    TypeInfo: header.Descr,
                    ElementCount: header.TotalElements,
                    ByteSize: entry.Length,
                    ShapeText: $"[{string.Join(", ", header.Shape)}]"));
            }
        }
        sw.Stop();

        Summary = new FileSummary(
            Path: path,
            FormatName: _isSparse ? "SciPy Sparse Matrix (.npz)" : "NumPy Archive (.npz)",
            Category: _isSparse ? DataCategory.GraphAndSparseBinaries : DataCategory.ArraysAndTensors,
            PreferredLayout: _isSparse ? ViewLayoutKind.SparseEdges : ViewLayoutKind.MatrixOrTensor,
            FileSizeBytes: _fileSize,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: false,
            SummaryText: $"{(_isSparse ? "Sparse CSR/COO" : "NPZ Archive")} | {_entries.Count} entries"
        );
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DataEntryInfo>>(_entries);

    private (NpyHeader Header, byte[] RawData) GetOrLoadArray(string entryFullName)
    {
        if (_loadedArrays.TryGetValue(entryFullName, out var cached))
            return cached;

        using var zip = ZipFile.OpenRead(_path);
        var entry = zip.GetEntry(entryFullName) ?? throw new KeyNotFoundException($"Entry {entryFullName} not found.");
        using var s = entry.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        byte[] all = ms.ToArray();
        var header = NpyCodec.ReadHeader(all);
        byte[] data = all[(int)header.DataOffset..];
        var item = (header, data);
        _loadedArrays[entryFullName] = item;
        return item;
    }

    public Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        if (entryId == "__sparse_edges__" && _isSparse)
            return Task.FromResult(ReadSparseEdgePage(startRow, rowCount, ct));

        var (header, data) = GetOrLoadArray(entryId);
        long totalRows = header.RowCount;
        int visibleCols = (int)Math.Min(header.ColCount, 256);
        int actualRows = (int)Math.Max(0, Math.Min(rowCount, totalRows - startRow));
        int elemSize = header.ElementByteSize;

        var cols = new List<ColumnSchema>(visibleCols + 1) { new("Index", "int64", false) };
        for (int c = 0; c < visibleCols; c++)
            cols.Add(new ColumnSchema($"[{c}]", header.Descr, true));

        var rows = new List<object?[]>(actualRows);
        for (int r = 0; r < actualRows; r++)
        {
            ct.ThrowIfCancellationRequested();
            long rowIdx = startRow + r;
            var rowArr = new object?[visibleCols + 1];
            rowArr[0] = rowIdx;
            for (int c = 0; c < visibleCols; c++)
            {
                if (_edits.TryGetValue((entryId, rowIdx, c), out var edited))
                {
                    rowArr[c + 1] = edited;
                }
                else
                {
                    long idx = header.FortranOrder ? ((long)c * totalRows + rowIdx) : (rowIdx * header.ColCount + c);
                    long off = idx * elemSize;
                    if (off + elemSize <= data.Length)
                        rowArr[c + 1] = NpyCodec.ReadElement(data.AsSpan((int)off, elemSize), header.Descr);
                }
            }
            rows.Add(rowArr);
        }

        return Task.FromResult(new TabularPage
        {
            TotalRows = totalRows,
            StartRow = startRow,
            Columns = cols,
            Rows = rows
        });
    }

    private TabularPage ReadSparseEdgePage(long startRow, int rowCount, CancellationToken ct)
    {
        var (fmtH, fmtD) = GetOrLoadArray("format.npy");
        string fmt = Convert.ToString(NpyCodec.ReadElement(fmtD, fmtH.Descr)) ?? "csr";
        var (dataH, dataD) = GetOrLoadArray("data.npy");
        long nnz = dataH.TotalElements;

        int actualRows = (int)Math.Max(0, Math.Min(rowCount, nnz - startRow));
        var cols = new List<ColumnSchema>
        {
            new("NNZ #", "int64", false),
            new("Row", "int64", false),
            new("Col", "int64", false),
            new("Value", dataH.Descr, true)
        };

        var rows = new List<object?[]>(actualRows);
        if (fmt.Equals("coo", StringComparison.OrdinalIgnoreCase))
        {
            var (rowH, rowD) = GetOrLoadArray("row.npy");
            var (colH, colD) = GetOrLoadArray("col.npy");
            for (int i = 0; i < actualRows; i++)
            {
                ct.ThrowIfCancellationRequested();
                long idx = startRow + i;
                object? rVal = NpyCodec.ReadElement(rowD.AsSpan((int)(idx * rowH.ElementByteSize), rowH.ElementByteSize), rowH.Descr);
                object? cVal = NpyCodec.ReadElement(colD.AsSpan((int)(idx * colH.ElementByteSize), colH.ElementByteSize), colH.Descr);
                object? vVal = _edits.TryGetValue(("data.npy", idx, 0), out var ed)
                    ? ed
                    : NpyCodec.ReadElement(dataD.AsSpan((int)(idx * dataH.ElementByteSize), dataH.ElementByteSize), dataH.Descr);
                rows.Add(new[] { idx, rVal, cVal, vVal });
            }
        }
        else
        {
            // CSR or CSC: binary search indptr for each nnz index
            var (indH, indD) = GetOrLoadArray("indices.npy");
            var (ptrH, ptrD) = GetOrLoadArray("indptr.npy");
            long numPtrs = ptrH.TotalElements;
            long[] indptr = new long[numPtrs];
            for (long p = 0; p < numPtrs; p++)
                indptr[p] = Convert.ToInt64(NpyCodec.ReadElement(ptrD.AsSpan((int)(p * ptrH.ElementByteSize), ptrH.ElementByteSize), ptrH.Descr));

            bool isCsc = fmt.Equals("csc", StringComparison.OrdinalIgnoreCase);
            for (int i = 0; i < actualRows; i++)
            {
                ct.ThrowIfCancellationRequested();
                long idx = startRow + i;
                int outer = UpperBound(indptr, idx) - 1;
                long inner = Convert.ToInt64(NpyCodec.ReadElement(indD.AsSpan((int)(idx * indH.ElementByteSize), indH.ElementByteSize), indH.Descr));
                object? vVal = _edits.TryGetValue(("data.npy", idx, 0), out var ed)
                    ? ed
                    : NpyCodec.ReadElement(dataD.AsSpan((int)(idx * dataH.ElementByteSize), dataH.ElementByteSize), dataH.Descr);

                rows.Add(isCsc
                    ? new object?[] { idx, inner, (long)outer, vVal }
                    : new object?[] { idx, (long)outer, inner, vVal });
            }
        }

        return new TabularPage
        {
            TotalRows = nnz,
            StartRow = startRow,
            Columns = cols,
            Rows = rows,
            PageNote = $"Sparse format: {fmt.ToUpperInvariant()} | Non-zero entries (NNZ): {nnz:N0}"
        };
    }

    private static int UpperBound(long[] arr, long target)
    {
        int lo = 0, hi = arr.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (arr[mid] <= target) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
    {
        var items = _entries.Select(e => new TreeNodeItem
        {
            Key = e.Name,
            Value = $"{e.TypeInfo} {e.ShapeText}",
            TypeName = e.Id
        }).ToList();
        return Task.FromResult<IReadOnlyList<TreeNodeItem>>(items);
    }

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default)
    {
        if (edit.EntryId == "__sparse_edges__" && edit.Column == 3)
            _edits[("data.npy", edit.Row, 0)] = edit.NewValue;
        else if (edit.Column > 0)
            _edits[(edit.EntryId, edit.Row, edit.Column - 1)] = edit.NewValue;
        return Task.CompletedTask;
    }

    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default)
        => throw new NotSupportedException("SQL queries are not supported on .npz archives.");

    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default)
        => throw new NotSupportedException("Vector search is not enabled for .npz archives.");

    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default)
    {
        string dest = targetPath ?? _path;
        string tmp = dest + ".tmp";

        foreach (var ((entry, row, col), val) in _edits)
        {
            var (header, data) = GetOrLoadArray(entry);
            long idx = header.FortranOrder ? ((long)col * header.RowCount + row) : (row * header.ColCount + col);
            long off = idx * header.ElementByteSize;
            NpyCodec.WriteElement(data.AsSpan((int)off, header.ElementByteSize), header.Descr, val);
        }

        using (var srcZip = ZipFile.OpenRead(_path))
        using (var dstZip = ZipFile.Open(tmp, ZipArchiveMode.Create))
        {
            foreach (var srcEntry in srcZip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var dstEntry = dstZip.CreateEntry(srcEntry.FullName, CompressionLevel.Optimal);
                using var dstStream = dstEntry.Open();
                if (_loadedArrays.TryGetValue(srcEntry.FullName, out var modified))
                {
                    byte[] hdrBytes = NpyCodec.BuildHeaderBytes(modified.Header);
                    dstStream.Write(hdrBytes, 0, hdrBytes.Length);
                    dstStream.Write(modified.RawData, 0, modified.RawData.Length);
                }
                else
                {
                    using var srcStream = srcEntry.Open();
                    srcStream.CopyTo(dstStream);
                }
            }
        }

        File.Move(tmp, dest, overwrite: true);
        _edits.Clear();
        return Task.CompletedTask;
    }

    public void Dispose() => _loadedArrays.Clear();
}
