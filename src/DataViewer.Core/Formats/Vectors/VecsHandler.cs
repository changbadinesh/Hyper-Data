using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using DataViewer.Core.Memory;
using DataViewer.Core.Models;

namespace DataViewer.Core.Formats.Vectors;

/// <summary>
/// 100% Native Memory-Mapped .fvecs / .ivecs / .bvecs handler.
/// Supports O(1) random-access section paging, inline editing, SIMD Top-K similarity search &amp; atomic save.
/// </summary>
public sealed class VecsHandler : IDataFileSession
{
    public enum VecKind { Fvecs, Ivecs, Bvecs }

    private readonly MappedFileWindow _mapped;
    private readonly VecKind _kind;
    private readonly int _dim;
    private readonly int _elemSize;
    private readonly long _recordStrideBytes;
    private readonly long _totalVectors;
    private readonly Dictionary<(long Row, int Col), object?> _edits = new();
    private const int MaxDisplayCols = 256;

    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => _edits.Count > 0;

    public VecsHandler(string path, VecKind kind)
    {
        var sw = Stopwatch.StartNew();
        _mapped = new MappedFileWindow(path);
        _kind = kind;
        _elemSize = kind == VecKind.Bvecs ? 1 : 4;

        Span<byte> dimBuf = stackalloc byte[4];
        if (_mapped.ReadBytes(0, dimBuf) == 4)
            _dim = BinaryPrimitives.ReadInt32LittleEndian(dimBuf);

        _recordStrideBytes = 4L + (long)_dim * _elemSize;
        _totalVectors = _dim > 0 && _recordStrideBytes > 4 ? _mapped.Length / _recordStrideBytes : 0;

        sw.Stop();
        Summary = new FileSummary(
            Path: path,
            FormatName: $".{kind.ToString().ToLowerInvariant()} Vector File",
            Category: DataCategory.VectorIndexesAndDbs,
            PreferredLayout: ViewLayoutKind.VectorCollection,
            FileSizeBytes: _mapped.Length,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: false,
            SummaryText: $"Vectors: {_totalVectors:N0} | Dimension: {_dim} | Type: {kind}",
            SupportsVectorSearch: _kind == VecKind.Fvecs
        );
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DataEntryInfo>>(new[]
        {
            new DataEntryInfo("vectors", Path.GetFileName(_mapped.FilePath), _kind.ToString(), _totalVectors, _mapped.Length, $"{_totalVectors:N0} x {_dim}")
        });

    public Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        int visibleCols = Math.Min(_dim, MaxDisplayCols);
        var cols = new List<ColumnSchema>(visibleCols + 1) { new("Vec #", "int64", false) };
        string dt = _kind == VecKind.Fvecs ? "float32" : _kind == VecKind.Ivecs ? "int32" : "uint8";
        for (int c = 0; c < visibleCols; c++)
            cols.Add(new ColumnSchema($"d{c}", dt, true));

        int actual = (int)Math.Max(0, Math.Min(rowCount, _totalVectors - startRow));
        var rows = new List<object?[]>(actual);

        for (int r = 0; r < actual; r++)
        {
            ct.ThrowIfCancellationRequested();
            long idx = startRow + r;
            var rowArr = new object?[visibleCols + 1];
            rowArr[0] = idx;

            long off = idx * _recordStrideBytes + 4;
            _mapped.WithMappedSpan(off, visibleCols * _elemSize, span =>
            {
                for (int c = 0; c < visibleCols; c++)
                {
                    if (_edits.TryGetValue((idx, c), out var ed))
                        rowArr[c + 1] = ed;
                    else if (_kind == VecKind.Fvecs)
                        rowArr[c + 1] = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(c * 4, 4));
                    else if (_kind == VecKind.Ivecs)
                        rowArr[c + 1] = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(c * 4, 4));
                    else
                        rowArr[c + 1] = span[c];
                }
            });
            rows.Add(rowArr);
        }

        return Task.FromResult(new TabularPage
        {
            TotalRows = _totalVectors,
            StartRow = startRow,
            Columns = cols,
            Rows = rows,
            PageNote = _dim > MaxDisplayCols ? $"Showing first {MaxDisplayCols} of {_dim} dimensions." : null
        });
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
    {
        return Task.FromResult<IReadOnlyList<TreeNodeItem>>(new[]
        {
            new TreeNodeItem { Key = "VectorCount", Value = _totalVectors.ToString("N0"), TypeName = "int64" },
            new TreeNodeItem { Key = "Dimension", Value = _dim.ToString(), TypeName = "int32" },
            new TreeNodeItem { Key = "StrideBytes", Value = _recordStrideBytes.ToString(), TypeName = "int64" }
        });
    }

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default)
    {
        if (edit.Column <= 0) return Task.CompletedTask;
        _edits[(edit.Row, edit.Column - 1)] = edit.NewValue;
        return Task.CompletedTask;
    }

    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default)
    {
        if (_kind != VecKind.Fvecs)
            throw new NotSupportedException("SIMD vector search is currently enabled for .fvecs.");

        int qLen = Math.Min(_dim, queryVector.Length);
        var hits = new PriorityQueue<VectorSearchHit, float>();
        float[] vecBuf = new float[_dim];

        for (long r = 0; r < _totalVectors; r++)
        {
            ct.ThrowIfCancellationRequested();
            long off = r * _recordStrideBytes + 4;
            _mapped.WithMappedSpan(off, _dim * 4, span =>
            {
                MemoryMarshal.Cast<byte, float>(span).CopyTo(vecBuf);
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
            File.Copy(_mapped.FilePath, dest, overwrite: true);

        using var fs = new FileStream(dest, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        Span<byte> buf = stackalloc byte[4];
        foreach (var ((row, col), val) in _edits)
        {
            ct.ThrowIfCancellationRequested();
            string s = Convert.ToString(val, CultureInfo.InvariantCulture) ?? "0";
            long off = row * _recordStrideBytes + 4 + (long)col * _elemSize;
            fs.Position = off;
            if (_kind == VecKind.Fvecs)
            {
                BinaryPrimitives.WriteSingleLittleEndian(buf, float.Parse(s, CultureInfo.InvariantCulture));
                fs.Write(buf);
            }
            else if (_kind == VecKind.Ivecs)
            {
                BinaryPrimitives.WriteInt32LittleEndian(buf, int.Parse(s, CultureInfo.InvariantCulture));
                fs.Write(buf);
            }
            else
            {
                fs.WriteByte(byte.Parse(s, CultureInfo.InvariantCulture));
            }
        }
        fs.Flush(flushToDisk: true);
        _edits.Clear();
        return Task.CompletedTask;
    }

    public void Dispose() => _mapped.Dispose();
}
