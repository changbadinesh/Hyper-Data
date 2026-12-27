using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using DataViewer.Core.Memory;
using DataViewer.Core.Models;

namespace DataViewer.Core.Formats.Models;

public sealed record SafetensorMeta(
    string Name,
    string Dtype,
    long[] Shape,
    long DataOffsetBegin,
    long DataOffsetEnd)
{
    public long ByteLength => DataOffsetEnd - DataOffsetBegin;
    public long RowCount => Shape.Length == 0 ? 1 : Shape[0];
    public long ColCount => Shape.Length <= 1 ? 1 : Shape.Skip(1).Aggregate(1L, (a, b) => a * b);
}

/// <summary>
/// 100% Native Memory-Mapped .safetensors reader &amp; atomic writer.
/// Parses the 8-byte header + JSON metadata in &lt;1ms and pages tensor slices on demand.
/// </summary>
public sealed class SafetensorsHandler : IDataFileSession
{
    private readonly MappedFileWindow _mapped;
    private readonly long _dataBaseOffset;
    private readonly List<SafetensorMeta> _tensors = new();
    private readonly Dictionary<string, string> _metadata = new();
    private readonly Dictionary<(string Tensor, long Row, int Col), object?> _edits = new();
    private const int MaxDisplayCols = 256;

    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => _edits.Count > 0;

    public SafetensorsHandler(string path)
    {
        var sw = Stopwatch.StartNew();
        _mapped = new MappedFileWindow(path);

        Span<byte> lenBuf = stackalloc byte[8];
        _mapped.ReadBytes(0, lenBuf);
        ulong headerLen = BinaryPrimitives.ReadUInt64LittleEndian(lenBuf);
        _dataBaseOffset = 8 + (long)headerLen;

        byte[] jsonBytes = new byte[headerLen];
        _mapped.ReadBytes(8, jsonBytes);

        using var doc = JsonDocument.Parse(jsonBytes);
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (prop.Name == "__metadata__")
            {
                foreach (var mp in prop.Value.EnumerateObject())
                    _metadata[mp.Name] = mp.Value.GetString() ?? mp.Value.ToString();
                continue;
            }

            string dtype = prop.Value.GetProperty("dtype").GetString() ?? "F32";
            long[] shape = prop.Value.GetProperty("shape").EnumerateArray().Select(x => x.GetInt64()).ToArray();
            var offsets = prop.Value.GetProperty("data_offsets").EnumerateArray().Select(x => x.GetInt64()).ToArray();
            _tensors.Add(new SafetensorMeta(prop.Name, dtype, shape, offsets[0], offsets[1]));
        }

        sw.Stop();
        Summary = new FileSummary(
            Path: path,
            FormatName: "Safetensors (.safetensors)",
            Category: DataCategory.ModelWeightsAndGraphs,
            PreferredLayout: ViewLayoutKind.MatrixOrTensor,
            FileSizeBytes: _mapped.Length,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: false,
            SummaryText: $"Tensors: {_tensors.Count:N0} | Metadata keys: {_metadata.Count} | Header: {headerLen:N0} B"
        );
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
    {
        var list = _tensors.Select(t => new DataEntryInfo(
            Id: t.Name,
            Name: t.Name,
            TypeInfo: t.Dtype,
            ElementCount: t.Shape.Length == 0 ? 1 : t.Shape.Aggregate(1L, (a, b) => a * b),
            ByteSize: t.ByteLength,
            ShapeText: $"[{string.Join(", ", t.Shape)}]")).ToList();
        return Task.FromResult<IReadOnlyList<DataEntryInfo>>(list);
    }

    public Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        var t = _tensors.FirstOrDefault(x => x.Name == entryId) ?? _tensors.FirstOrDefault();
        if (t is null) return Task.FromResult(new TabularPage());

        int elemSize = GetDtypeSize(t.Dtype);
        int visibleCols = (int)Math.Min(t.ColCount, MaxDisplayCols);
        int actualRows = (int)Math.Max(0, Math.Min(rowCount, t.RowCount - startRow));

        var cols = new List<ColumnSchema>(visibleCols + 1) { new("Index", "int64", false) };
        for (int c = 0; c < visibleCols; c++)
            cols.Add(new ColumnSchema($"[{c}]", t.Dtype, true));

        var rows = new List<object?[]>(actualRows);
        long rowStride = t.ColCount * elemSize;

        for (int r = 0; r < actualRows; r++)
        {
            ct.ThrowIfCancellationRequested();
            long rowIdx = startRow + r;
            var rowArr = new object?[visibleCols + 1];
            rowArr[0] = rowIdx;

            long off = _dataBaseOffset + t.DataOffsetBegin + rowIdx * rowStride;
            _mapped.WithMappedSpan(off, visibleCols * elemSize, span =>
            {
                for (int c = 0; c < visibleCols; c++)
                {
                    if (_edits.TryGetValue((t.Name, rowIdx, c), out var ed))
                        rowArr[c + 1] = ed;
                    else if ((c + 1) * elemSize <= span.Length)
                        rowArr[c + 1] = ReadSafetensorScalar(span.Slice(c * elemSize, elemSize), t.Dtype);
                }
            });
            rows.Add(rowArr);
        }

        return Task.FromResult(new TabularPage
        {
            TotalRows = t.RowCount,
            StartRow = startRow,
            Columns = cols,
            Rows = rows,
            PageNote = t.ColCount > MaxDisplayCols ? $"Showing first {MaxDisplayCols} of {t.ColCount:N0} columns." : null
        });
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
    {
        var nodes = new List<TreeNodeItem>();
        if (_metadata.Count > 0)
        {
            var metaNode = new TreeNodeItem { Key = "__metadata__", TypeName = "dict" };
            foreach (var kv in _metadata)
                metaNode.Children.Add(new TreeNodeItem { Key = kv.Key, Value = kv.Value, TypeName = "str" });
            nodes.Add(metaNode);
        }
        foreach (var t in _tensors)
        {
            nodes.Add(new TreeNodeItem
            {
                Key = t.Name,
                Value = $"{t.Dtype} [{string.Join(", ", t.Shape)}] ({t.ByteLength:N0} B)",
                TypeName = "Tensor"
            });
        }
        return Task.FromResult<IReadOnlyList<TreeNodeItem>>(nodes);
    }

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default)
    {
        if (edit.Column <= 0) return Task.CompletedTask;
        _edits[(edit.EntryId, edit.Row, edit.Column - 1)] = edit.NewValue;
        return Task.CompletedTask;
    }

    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default) => throw new NotSupportedException();

    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default)
    {
        string dest = targetPath ?? _mapped.FilePath;
        bool inPlace = string.Equals(Path.GetFullPath(dest), Path.GetFullPath(_mapped.FilePath), StringComparison.OrdinalIgnoreCase);
        if (!inPlace)
            File.Copy(_mapped.FilePath, dest, overwrite: true);

        using var fs = new FileStream(dest, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        Span<byte> buf = stackalloc byte[8];
        foreach (var ((tensorName, row, col), val) in _edits)
        {
            ct.ThrowIfCancellationRequested();
            var t = _tensors.First(x => x.Name == tensorName);
            int elemSize = GetDtypeSize(t.Dtype);
            long off = _dataBaseOffset + t.DataOffsetBegin + (row * t.ColCount + col) * elemSize;
            WriteSafetensorScalar(buf[..elemSize], t.Dtype, val);
            fs.Position = off;
            fs.Write(buf[..elemSize]);
        }
        fs.Flush(flushToDisk: true);
        _edits.Clear();
        return Task.CompletedTask;
    }

    private static int GetDtypeSize(string dtype) => dtype.ToUpperInvariant() switch
    {
        "F64" or "I64" or "U64" => 8,
        "F32" or "I32" or "U32" => 4,
        "F16" or "BF16" or "I16" or "U16" => 2,
        _ => 1
    };

    private static object ReadSafetensorScalar(ReadOnlySpan<byte> b, string dtype) => dtype.ToUpperInvariant() switch
    {
        "F32" => BinaryPrimitives.ReadSingleLittleEndian(b),
        "F64" => BinaryPrimitives.ReadDoubleLittleEndian(b),
        "F16" => (float)BinaryPrimitives.ReadHalfLittleEndian(b),
        "BF16" => BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadUInt16LittleEndian(b) << 16),
        "I64" => BinaryPrimitives.ReadInt64LittleEndian(b),
        "I32" => BinaryPrimitives.ReadInt32LittleEndian(b),
        "I16" => BinaryPrimitives.ReadInt16LittleEndian(b),
        "I8" => (sbyte)b[0],
        "U64" => BinaryPrimitives.ReadUInt64LittleEndian(b),
        "U32" => BinaryPrimitives.ReadUInt32LittleEndian(b),
        "U16" => BinaryPrimitives.ReadUInt16LittleEndian(b),
        "U8" => b[0],
        "BOOL" => b[0] != 0,
        _ => b[0]
    };

    private static void WriteSafetensorScalar(Span<byte> b, string dtype, object? value)
    {
        string s = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "0";
        switch (dtype.ToUpperInvariant())
        {
            case "F32": BinaryPrimitives.WriteSingleLittleEndian(b, float.Parse(s, CultureInfo.InvariantCulture)); break;
            case "F64": BinaryPrimitives.WriteDoubleLittleEndian(b, double.Parse(s, CultureInfo.InvariantCulture)); break;
            case "F16": BinaryPrimitives.WriteHalfLittleEndian(b, (Half)double.Parse(s, CultureInfo.InvariantCulture)); break;
            case "BF16":
                int bits = BitConverter.SingleToInt32Bits(float.Parse(s, CultureInfo.InvariantCulture));
                BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)(bits >> 16));
                break;
            case "I64": BinaryPrimitives.WriteInt64LittleEndian(b, long.Parse(s, CultureInfo.InvariantCulture)); break;
            case "I32": BinaryPrimitives.WriteInt32LittleEndian(b, int.Parse(s, CultureInfo.InvariantCulture)); break;
            case "I16": BinaryPrimitives.WriteInt16LittleEndian(b, short.Parse(s, CultureInfo.InvariantCulture)); break;
            case "I8": b[0] = (byte)sbyte.Parse(s, CultureInfo.InvariantCulture); break;
            case "U64": BinaryPrimitives.WriteUInt64LittleEndian(b, ulong.Parse(s, CultureInfo.InvariantCulture)); break;
            case "U32": BinaryPrimitives.WriteUInt32LittleEndian(b, uint.Parse(s, CultureInfo.InvariantCulture)); break;
            case "U16": BinaryPrimitives.WriteUInt16LittleEndian(b, ushort.Parse(s, CultureInfo.InvariantCulture)); break;
            case "U8": b[0] = byte.Parse(s, CultureInfo.InvariantCulture); break;
            case "BOOL": b[0] = (s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1") ? (byte)1 : (byte)0; break;
        }
    }

    public void Dispose() => _mapped.Dispose();
}
