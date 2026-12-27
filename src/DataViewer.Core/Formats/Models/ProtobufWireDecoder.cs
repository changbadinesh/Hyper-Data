using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using DataViewer.Core.Memory;
using DataViewer.Core.Models;

namespace DataViewer.Core.Formats.Models;

public sealed class ProtobufField
{
    public int FieldNumber { get; init; }
    public int WireType { get; init; }
    public ulong VarintValue { get; init; }
    public ulong Fixed64Value { get; init; }
    public uint Fixed32Value { get; init; }
    public byte[]? BytesValue { get; init; }

    public string? StringValue
    {
        get
        {
            if (BytesValue is null) return null;
            foreach (byte b in BytesValue)
                if (b < 0x20 && b != '\t' && b != '\n' && b != '\r')
                    return null;
            return Encoding.UTF8.GetString(BytesValue);
        }
    }
}

/// <summary>
/// High-speed Span&lt;byte&gt; Protobuf wire decoder &amp; ONNX / TensorFlow .pb graph inspector.
/// </summary>
public static class ProtobufWireDecoder
{
    public static List<ProtobufField> DecodeMessage(ReadOnlySpan<byte> data, int maxFields = 10000)
    {
        var list = new List<ProtobufField>();
        int pos = 0;
        while (pos < data.Length && list.Count < maxFields)
        {
            if (!TryReadVarint(data, ref pos, out ulong tag)) break;
            int fieldNum = (int)(tag >> 3);
            int wireType = (int)(tag & 0x7);
            if (fieldNum <= 0) break;

            switch (wireType)
            {
                case 0: // Varint
                    if (!TryReadVarint(data, ref pos, out ulong v)) return list;
                    list.Add(new ProtobufField { FieldNumber = fieldNum, WireType = 0, VarintValue = v });
                    break;
                case 1: // 64-bit
                    if (pos + 8 > data.Length) return list;
                    ulong f64 = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(pos, 8));
                    pos += 8;
                    list.Add(new ProtobufField { FieldNumber = fieldNum, WireType = 1, Fixed64Value = f64 });
                    break;
                case 2: // Length-delimited
                    if (!TryReadVarint(data, ref pos, out ulong len)) return list;
                    if ((long)len > data.Length - pos) return list;
                    byte[] bytes = data.Slice(pos, (int)len).ToArray();
                    pos += (int)len;
                    list.Add(new ProtobufField { FieldNumber = fieldNum, WireType = 2, BytesValue = bytes });
                    break;
                case 5: // 32-bit
                    if (pos + 4 > data.Length) return list;
                    uint f32 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4));
                    pos += 4;
                    list.Add(new ProtobufField { FieldNumber = fieldNum, WireType = 5, Fixed32Value = f32 });
                    break;
                default:
                    return list;
            }
        }
        return list;
    }

    private static bool TryReadVarint(ReadOnlySpan<byte> data, ref int pos, out ulong value)
    {
        value = 0;
        int shift = 0;
        while (pos < data.Length)
        {
            byte b = data[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return true;
            shift += 7;
            if (shift > 63) return false;
        }
        return false;
    }

    public static TreeNodeItem ToTreeNode(ProtobufField f, int depth = 0)
    {
        var node = new TreeNodeItem { Key = $"Field #{f.FieldNumber}", TypeName = $"wire={f.WireType}" };
        switch (f.WireType)
        {
            case 0:
                node.Value = $"{f.VarintValue} (0x{f.VarintValue:X})";
                break;
            case 1:
                node.Value = $"fixed64={f.Fixed64Value} / f64={BitConverter.UInt64BitsToDouble(f.Fixed64Value)}";
                break;
            case 5:
                node.Value = $"fixed32={f.Fixed32Value} / f32={BitConverter.UInt32BitsToSingle(f.Fixed32Value)}";
                break;
            case 2:
                string? str = f.StringValue;
                if (str is not null)
                {
                    node.Value = str.Length > 200 ? str[..200] + "..." : str;
                }
                else if (f.BytesValue is { Length: > 0 } b)
                {
                    node.Value = $"<{b.Length:N0} bytes>";
                    if (depth < 3 && b.Length <= 256_000)
                    {
                        var sub = DecodeMessage(b, 64);
                        if (sub.Count > 0)
                            foreach (var sf in sub) node.Children.Add(ToTreeNode(sf, depth + 1));
                    }
                }
                break;
        }
        return node;
    }
}

/// <summary>
/// Native .onnx and TensorFlow .pb Protobuf graph handler.
/// Decodes ModelProto / GraphProto / NodeProto / TensorProto cleanly without external dependencies.
/// </summary>
public sealed class ProtobufGraphHandler : IDataFileSession
{
    private readonly MappedFileWindow _mapped;
    private readonly bool _isOnnx;
    private readonly List<TreeNodeItem> _tree = new();
    private readonly List<(string Name, string OpType, string Inputs, string Outputs)> _nodes = new();

    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => false;

    public ProtobufGraphHandler(string path, bool isOnnx)
    {
        var sw = Stopwatch.StartNew();
        _mapped = new MappedFileWindow(path);
        _isOnnx = isOnnx;

        int readLen = (int)Math.Min(_mapped.Length, 32_000_000);
        _mapped.WithMappedSpan(0, readLen, span =>
        {
            var topFields = ProtobufWireDecoder.DecodeMessage(span, 2000);
            if (_isOnnx)
                ParseOnnx(topFields);
            else
                ParseGenericPb(topFields);
        });
        sw.Stop();

        Summary = new FileSummary(
            Path: path,
            FormatName: _isOnnx ? "ONNX Model (.onnx)" : "TensorFlow / Protobuf Graph (.pb)",
            Category: DataCategory.ModelWeightsAndGraphs,
            PreferredLayout: ViewLayoutKind.TreeAndProperties,
            FileSizeBytes: _mapped.Length,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: true,
            SummaryText: _isOnnx
                ? $"ONNX Graph | Nodes: {_nodes.Count:N0} | Top Fields: {_tree.Count}"
                : $"Protobuf Graph | Top Fields: {_tree.Count:N0}"
        );
    }

    private void ParseOnnx(List<ProtobufField> top)
    {
        foreach (var f in top)
        {
            switch (f.FieldNumber)
            {
                case 1: _tree.Add(new TreeNodeItem { Key = "ir_version", Value = f.VarintValue.ToString(), TypeName = "int64" }); break;
                case 2: _tree.Add(new TreeNodeItem { Key = "producer_name", Value = f.StringValue ?? "", TypeName = "string" }); break;
                case 3: _tree.Add(new TreeNodeItem { Key = "producer_version", Value = f.StringValue ?? "", TypeName = "string" }); break;
                case 4: _tree.Add(new TreeNodeItem { Key = "domain", Value = f.StringValue ?? "", TypeName = "string" }); break;
                case 5: _tree.Add(new TreeNodeItem { Key = "model_version", Value = f.VarintValue.ToString(), TypeName = "int64" }); break;
                case 7 when f.BytesValue is not null:
                    var graphNode = new TreeNodeItem { Key = "graph", TypeName = "GraphProto" };
                    foreach (var gf in ProtobufWireDecoder.DecodeMessage(f.BytesValue, 5000))
                    {
                        if (gf.FieldNumber == 1 && gf.BytesValue is not null) // NodeProto
                        {
                            var nf = ProtobufWireDecoder.DecodeMessage(gf.BytesValue, 64);
                            string inputs = string.Join(", ", nf.Where(x => x.FieldNumber == 1).Select(x => x.StringValue));
                            string outputs = string.Join(", ", nf.Where(x => x.FieldNumber == 2).Select(x => x.StringValue));
                            string name = nf.FirstOrDefault(x => x.FieldNumber == 3)?.StringValue ?? "";
                            string opType = nf.FirstOrDefault(x => x.FieldNumber == 4)?.StringValue ?? "?";
                            _nodes.Add((name, opType, inputs, outputs));
                            graphNode.Children.Add(new TreeNodeItem { Key = $"{opType} ({name})", Value = $"[{inputs}] -> [{outputs}]", TypeName = "NodeProto" });
                        }
                        else if (gf.FieldNumber == 2)
                        {
                            graphNode.Children.Add(new TreeNodeItem { Key = "name", Value = gf.StringValue ?? "", TypeName = "string" });
                        }
                        else if (gf.FieldNumber == 5 && gf.BytesValue is not null) // Initializer
                        {
                            var tf = ProtobufWireDecoder.DecodeMessage(gf.BytesValue, 16);
                            string tName = tf.FirstOrDefault(x => x.FieldNumber == 8)?.StringValue ?? "tensor";
                            string dims = string.Join("x", tf.Where(x => x.FieldNumber == 1).Select(x => x.VarintValue));
                            graphNode.Children.Add(new TreeNodeItem { Key = $"Initializer: {tName}", Value = $"shape=[{dims}] ({gf.BytesValue.Length:N0} B)", TypeName = "TensorProto" });
                        }
                    }
                    _tree.Add(graphNode);
                    break;
            }
        }
    }

    private void ParseGenericPb(List<ProtobufField> top)
    {
        foreach (var f in top)
            _tree.Add(ProtobufWireDecoder.ToTreeNode(f));
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
    {
        return Task.FromResult<IReadOnlyList<DataEntryInfo>>(new[]
        {
            new DataEntryInfo("graph", _isOnnx ? "ONNX Nodes" : "Protobuf Fields", "Graph", _isOnnx ? _nodes.Count : _tree.Count, _mapped.Length)
        });
    }

    public Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        if (_isOnnx && _nodes.Count > 0)
        {
            var cols = new List<ColumnSchema>
            {
                new("#", "int64", false),
                new("OpType", "string", false),
                new("Name", "string", false),
                new("Inputs", "string", false),
                new("Outputs", "string", false)
            };
            int actual = (int)Math.Max(0, Math.Min(rowCount, _nodes.Count - startRow));
            var rows = new List<object?[]>(actual);
            for (int i = 0; i < actual; i++)
            {
                var n = _nodes[(int)startRow + i];
                rows.Add(new object?[] { startRow + i, n.OpType, n.Name, n.Inputs, n.Outputs });
            }
            return Task.FromResult(new TabularPage { TotalRows = _nodes.Count, StartRow = startRow, Columns = cols, Rows = rows });
        }

        var pCols = new List<ColumnSchema> { new("Field", "string", false), new("Type", "string", false), new("Value", "string", false) };
        int pActual = (int)Math.Max(0, Math.Min(rowCount, _tree.Count - startRow));
        var pRows = new List<object?[]>(pActual);
        for (int i = 0; i < pActual; i++)
        {
            var t = _tree[(int)startRow + i];
            pRows.Add(new object?[] { t.Key, t.TypeName, t.Value });
        }
        return Task.FromResult(new TabularPage { TotalRows = _tree.Count, StartRow = startRow, Columns = pCols, Rows = pRows });
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<TreeNodeItem>>(_tree);

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default) => Task.CompletedTask;
    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default) => throw new NotSupportedException();
    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default) => Task.CompletedTask;
    public void Dispose() => _mapped.Dispose();
}
