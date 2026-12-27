using System.Diagnostics;
using DataViewer.Core.Memory;
using DataViewer.Core.Models;

namespace DataViewer.Core.Formats.Arrays;

/// <summary>
/// Section-wise, memory-mapped .npy reader &amp; editor.
/// Maps only the requested row window so multi-GB arrays open in &lt;5ms.
/// </summary>
public sealed class NpyHandler : IDataFileSession
{
    private readonly MappedFileWindow _mapped;
    private readonly NpyHeader _header;
    private readonly Dictionary<(long Row, int Col), object?> _edits = new();
    private const int MaxDisplayCols = 256;

    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => _edits.Count > 0;
    public NpyHeader Header => _header;

    public NpyHandler(string path)
    {
        var sw = Stopwatch.StartNew();
        _mapped = new MappedFileWindow(path);

        int probeLen = (int)Math.Min(65536, _mapped.Length);
        byte[] probe = new byte[probeLen];
        _mapped.ReadBytes(0, probe);
        _header = NpyCodec.ReadHeader(probe);
        sw.Stop();

        string shapeStr = "[" + string.Join(", ", _header.Shape) + "]";
        Summary = new FileSummary(
            Path: path,
            FormatName: $"NumPy Array (.npy v{_header.MajorVersion}.{_header.MinorVersion})",
            Category: DataCategory.ArraysAndTensors,
            PreferredLayout: ViewLayoutKind.MatrixOrTensor,
            FileSizeBytes: _mapped.Length,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: false,
            SummaryText: $"Shape: {shapeStr} | Dtype: {_header.Descr} | Elements: {_header.TotalElements:N0} | Order: {(_header.FortranOrder ? "Fortran" : "C")}"
        );
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
    {
        string shapeStr = "[" + string.Join(", ", _header.Shape) + "]";
        var entry = new DataEntryInfo(
            Id: "array",
            Name: Path.GetFileNameWithoutExtension(_mapped.FilePath),
            TypeInfo: _header.Descr,
            ElementCount: _header.TotalElements,
            ByteSize: _header.TotalElements * _header.ElementByteSize,
            ShapeText: shapeStr);
        return Task.FromResult<IReadOnlyList<DataEntryInfo>>(new[] { entry });
    }

    public Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        long totalRows = _header.RowCount;
        long totalCols = _header.ColCount;
        int visibleCols = (int)Math.Min(totalCols, MaxDisplayCols);

        if (startRow < 0) startRow = 0;
        if (startRow >= totalRows)
        {
            return Task.FromResult(new TabularPage
            {
                TotalRows = totalRows,
                StartRow = startRow,
                Columns = BuildColumns(visibleCols),
                Rows = new List<object?[]>()
            });
        }

        int actualRows = (int)Math.Min(rowCount, totalRows - startRow);
        long rowStrideBytes = totalCols * _header.ElementByteSize;
        long readStartOffset = _header.DataOffset + startRow * rowStrideBytes;
        int elemSize = _header.ElementByteSize;

        var rows = new List<object?[]>(actualRows);
        Span<byte> elemBuf = elemSize <= 256 ? stackalloc byte[elemSize] : new byte[elemSize];
        for (int r = 0; r < actualRows; r++)
        {
            ct.ThrowIfCancellationRequested();
            long rowIdx = startRow + r;
            var rowArr = new object?[visibleCols + 1];
            rowArr[0] = rowIdx;

            if (!_header.FortranOrder)
            {
                long rowByteOffset = readStartOffset + (long)r * rowStrideBytes;
                int bytesNeeded = visibleCols * elemSize;
                _mapped.WithMappedSpan(rowByteOffset, bytesNeeded, span =>
                {
                    for (int c = 0; c < visibleCols; c++)
                    {
                        if (_edits.TryGetValue((rowIdx, c), out var edited))
                            rowArr[c + 1] = edited;
                        else if ((c + 1) * elemSize <= span.Length)
                            rowArr[c + 1] = NpyCodec.ReadElement(span.Slice(c * elemSize, elemSize), _header.Descr);
                    }
                });
            }
            else
            {
                for (int c = 0; c < visibleCols; c++)
                {
                    if (_edits.TryGetValue((rowIdx, c), out var edited))
                    {
                        rowArr[c + 1] = edited;
                    }
                    else
                    {
                        long off = _header.DataOffset + ((long)c * totalRows + rowIdx) * elemSize;
                        _mapped.ReadBytes(off, elemBuf);
                        rowArr[c + 1] = NpyCodec.ReadElement(elemBuf, _header.Descr);
                    }
                }
            }
            rows.Add(rowArr);
        }

        string? note = totalCols > MaxDisplayCols
            ? $"Showing first {MaxDisplayCols} of {totalCols:N0} columns for UI speed."
            : null;

        return Task.FromResult(new TabularPage
        {
            TotalRows = totalRows,
            StartRow = startRow,
            Columns = BuildColumns(visibleCols),
            Rows = rows,
            PageNote = note
        });
    }

    private IReadOnlyList<ColumnSchema> BuildColumns(int visibleCols)
    {
        var cols = new List<ColumnSchema>(visibleCols + 1)
        {
            new("Index", "int64", IsEditable: false)
        };
        for (int c = 0; c < visibleCols; c++)
            cols.Add(new ColumnSchema($"[{c}]", _header.Descr, IsEditable: true));
        return cols;
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
    {
        var root = new TreeNodeItem { Key = "NPY Header", TypeName = "Metadata" };
        root.Children.Add(new TreeNodeItem { Key = "Version", Value = $"{_header.MajorVersion}.{_header.MinorVersion}", TypeName = "version" });
        root.Children.Add(new TreeNodeItem { Key = "Dtype", Value = _header.Descr, TypeName = "dtype" });
        root.Children.Add(new TreeNodeItem { Key = "Shape", Value = $"[{string.Join(", ", _header.Shape)}]", TypeName = "tuple" });
        root.Children.Add(new TreeNodeItem { Key = "FortranOrder", Value = _header.FortranOrder.ToString(), TypeName = "bool" });
        root.Children.Add(new TreeNodeItem { Key = "DataOffset", Value = $"0x{_header.DataOffset:X}", TypeName = "offset" });
        return Task.FromResult<IReadOnlyList<TreeNodeItem>>(new[] { root });
    }

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default)
    {
        if (edit.Column <= 0) return Task.CompletedTask;
        _edits[(edit.Row, edit.Column - 1)] = edit.NewValue;
        return Task.CompletedTask;
    }

    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default)
        => throw new NotSupportedException("SQL queries are not supported on .npy arrays.");

    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default)
    {
        if (_header.Shape.Length != 2 || _header.Descr is not ("<f4" or "f4"))
            throw new NotSupportedException("Vector search requires a 2D float32 .npy array.");

        long rows = _header.RowCount;
        int dim = (int)_header.ColCount;
        int qLen = Math.Min(dim, queryVector.Length);
        var hits = new PriorityQueue<VectorSearchHit, float>();
        float[] vecBuf = new float[dim];

        for (long r = 0; r < rows; r++)
        {
            ct.ThrowIfCancellationRequested();
            long off = _header.DataOffset + r * dim * 4L;
            _mapped.WithMappedSpan(off, dim * 4, span =>
            {
                System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(span).CopyTo(vecBuf);
            });
            float score = cosine
                ? MappedFileWindow.CosineSimilaritySimd(vecBuf.AsSpan(0, qLen), queryVector.AsSpan(0, qLen))
                : -MappedFileWindow.L2DistanceSquaredSimd(vecBuf.AsSpan(0, qLen), queryVector.AsSpan(0, qLen));

            if (hits.Count < topK)
                hits.Enqueue(new VectorSearchHit(r, score, $"[{string.Join(", ", vecBuf.Take(4).Select(x => x.ToString("G4")))}...]"), score);
            else if (hits.TryPeek(out _, out float minScore) && score > minScore)
            {
                hits.Dequeue();
                hits.Enqueue(new VectorSearchHit(r, score, $"[{string.Join(", ", vecBuf.Take(4).Select(x => x.ToString("G4")))}...]"), score);
            }
        }

        var result = new List<VectorSearchHit>(hits.Count);
        while (hits.Count > 0) result.Add(hits.Dequeue());
        result.Reverse();
        return Task.FromResult<IReadOnlyList<VectorSearchHit>>(result);
    }

    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default)
    {
        string dest = targetPath ?? _mapped.FilePath;
        bool inPlace = string.Equals(Path.GetFullPath(dest), Path.GetFullPath(_mapped.FilePath), StringComparison.OrdinalIgnoreCase);

        if (!inPlace)
        {
            File.Copy(_mapped.FilePath, dest, overwrite: true);
        }

        using var fs = new FileStream(dest, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        byte[] buf = new byte[_header.ElementByteSize];
        foreach (var ((row, col), val) in _edits)
        {
            ct.ThrowIfCancellationRequested();
            long elemOffset = _header.FortranOrder
                ? _header.DataOffset + ((long)col * _header.RowCount + row) * _header.ElementByteSize
                : _header.DataOffset + (row * _header.ColCount + col) * _header.ElementByteSize;
            NpyCodec.WriteElement(buf, _header.Descr, val);
            fs.Position = elemOffset;
            fs.Write(buf, 0, buf.Length);
        }
        fs.Flush(flushToDisk: true);
        _edits.Clear();
        return Task.CompletedTask;
    }

    public void Dispose() => _mapped.Dispose();
}
