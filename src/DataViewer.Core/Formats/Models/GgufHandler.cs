using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using DataViewer.Core.Memory;
using DataViewer.Core.Models;

namespace DataViewer.Core.Formats.Models;

/// <summary>
/// Native Memory-Mapped GGUF (llama.cpp / quantized LLM weights) reader.
/// Reads GGUF magic, version, tensor count, KV metadata count, and KV pairs in &lt;1ms.
/// </summary>
public sealed class GgufHandler : IDataFileSession
{
    private readonly MappedFileWindow _mapped;
    private readonly uint _version;
    private readonly ulong _tensorCount;
    private readonly ulong _kvCount;
    private readonly List<TreeNodeItem> _kvs = new();

    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => false;

    public GgufHandler(string path)
    {
        var sw = Stopwatch.StartNew();
        _mapped = new MappedFileWindow(path);

        Span<byte> hdr = stackalloc byte[24];
        if (_mapped.ReadBytes(0, hdr) >= 24)
        {
            _version = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(4, 4));
            _tensorCount = BinaryPrimitives.ReadUInt64LittleEndian(hdr.Slice(8, 8));
            _kvCount = BinaryPrimitives.ReadUInt64LittleEndian(hdr.Slice(16, 8));
            ParseKvHeader();
        }

        sw.Stop();
        Summary = new FileSummary(
            Path: path,
            FormatName: $"GGUF LLM Weights (v{_version})",
            Category: DataCategory.ModelWeightsAndGraphs,
            PreferredLayout: ViewLayoutKind.TabularGrid,
            FileSizeBytes: _mapped.Length,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: true,
            SummaryText: $"GGUF v{_version} | Tensors: {_tensorCount:N0} | KV Metadata: {_kvCount:N0}"
        );
    }

    private void ParseKvHeader()
    {
        int probeLen = (int)Math.Min(_mapped.Length, 256_000);
        byte[] buf = new byte[probeLen];
        _mapped.ReadBytes(0, buf);
        int pos = 24;

        for (ulong i = 0; i < Math.Min(_kvCount, 200UL) && pos + 12 < buf.Length; i++)
        {
            ulong keyLen = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(pos, 8));
            pos += 8;
            if (pos + (int)keyLen + 4 > buf.Length) break;
            string key = Encoding.UTF8.GetString(buf, pos, (int)keyLen);
            pos += (int)keyLen;

            uint vtype = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos, 4));
            pos += 4;
            string val = ReadGgufValue(buf, ref pos, vtype);
            _kvs.Add(new TreeNodeItem { Key = key, Value = val, TypeName = $"gguf_type_{vtype}" });
        }
    }

    private static string ReadGgufValue(byte[] buf, ref int pos, uint vtype)
    {
        switch (vtype)
        {
            case 0: case 1: return pos + 1 <= buf.Length ? buf[pos++].ToString() : "";
            case 2: case 3: if (pos + 2 > buf.Length) return ""; pos += 2; return BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(pos - 2, 2)).ToString();
            case 4: case 5: if (pos + 4 > buf.Length) return ""; pos += 4; return BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos - 4, 4)).ToString();
            case 6: if (pos + 4 > buf.Length) return ""; pos += 4; return BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(pos - 4, 4)).ToString("G6");
            case 7: return pos + 1 <= buf.Length ? (buf[pos++] != 0).ToString() : "";
            case 8:
                if (pos + 8 > buf.Length) return "";
                ulong slen = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(pos, 8));
                pos += 8;
                int take = (int)Math.Min(slen, (ulong)Math.Max(0, buf.Length - pos));
                string s = Encoding.UTF8.GetString(buf, pos, take);
                pos += (int)Math.Min(slen, (ulong)(buf.Length - pos));
                return s;
            case 10: case 11: if (pos + 8 > buf.Length) return ""; pos += 8; return BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(pos - 8, 8)).ToString();
            default: pos = buf.Length; return $"<type {vtype}>";
        }
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DataEntryInfo>>(new[]
        {
            new DataEntryInfo("kv", "GGUF Metadata & Tensors", $"v{_version}", (long)_kvCount, _mapped.Length)
        });

    public Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        var cols = new List<ColumnSchema> { new("#", "int64", false), new("Key", "string", false), new("Type", "string", false), new("Value", "string", false) };
        int actual = (int)Math.Max(0, Math.Min(rowCount, _kvs.Count - startRow));
        var rows = new List<object?[]>(actual);
        for (int i = 0; i < actual; i++)
        {
            var kv = _kvs[(int)startRow + i];
            rows.Add(new object?[] { startRow + i, kv.Key, kv.TypeName, kv.Value });
        }
        return Task.FromResult(new TabularPage { TotalRows = _kvs.Count, StartRow = startRow, Columns = cols, Rows = rows });
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<TreeNodeItem>>(_kvs);

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default) => Task.CompletedTask;
    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default) => throw new NotSupportedException();
    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default) => Task.CompletedTask;
    public void Dispose() => _mapped.Dispose();
}
