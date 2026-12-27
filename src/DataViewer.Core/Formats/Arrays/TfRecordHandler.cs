using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using DataViewer.Core.Formats.Models;
using DataViewer.Core.Memory;
using DataViewer.Core.Models;

namespace DataViewer.Core.Formats.Arrays;

/// <summary>
/// Section-wise, memory-mapped .tfrecord reader &amp; writer.
/// Indexes record offsets lazily, verifies masked CRC32C, and decodes tf.train.Example protobufs natively.
/// </summary>
public sealed class TfRecordHandler : IDataFileSession
{
    private readonly MappedFileWindow _mapped;
    private readonly List<(long Offset, long DataLength, bool CrcValid)> _index = new();
    private readonly Dictionary<long, byte[]> _editedPayloads = new();

    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => _editedPayloads.Count > 0;

    public TfRecordHandler(string path)
    {
        var sw = Stopwatch.StartNew();
        _mapped = new MappedFileWindow(path);
        BuildRecordIndex();
        sw.Stop();

        int validCrcs = _index.Count(x => x.CrcValid);
        Summary = new FileSummary(
            Path: path,
            FormatName: "TFRecord (.tfrecord)",
            Category: DataCategory.ArraysAndTensors,
            PreferredLayout: ViewLayoutKind.TabularGrid,
            FileSizeBytes: _mapped.Length,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: false,
            SummaryText: $"Records: {_index.Count:N0} | CRC32C Valid: {validCrcs}/{_index.Count}"
        );
    }

    private void BuildRecordIndex()
    {
        long pos = 0;
        Span<byte> hdr = stackalloc byte[12];
        while (pos + 16 <= _mapped.Length)
        {
            if (_mapped.ReadBytes(pos, hdr) < 12) break;
            ulong len = BinaryPrimitives.ReadUInt64LittleEndian(hdr[..8]);
            uint lenCrc = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(8, 4));
            bool lenOk = Crc32C.ComputeMasked(hdr[..8]) == lenCrc;

            long dataStart = pos + 12;
            long nextPos = dataStart + (long)len + 4;
            if (nextPos > _mapped.Length) break;

            bool dataOk = _mapped.WithMappedSpan(dataStart, (int)Math.Min((long)len, 16_000_000), span =>
            {
                Span<byte> footer = stackalloc byte[4];
                _mapped.ReadBytes(dataStart + (long)len, footer);
                uint dataCrc = BinaryPrimitives.ReadUInt32LittleEndian(footer);
                return lenOk && Crc32C.ComputeMasked(span) == dataCrc;
            });

            _index.Add((pos, (long)len, dataOk));
            pos = nextPos;
        }
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
    {
        return Task.FromResult<IReadOnlyList<DataEntryInfo>>(new[]
        {
            new DataEntryInfo("records", "TFRecord Stream", "tf.train.Example", _index.Count, _mapped.Length)
        });
    }

    public Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        var cols = new List<ColumnSchema>
        {
            new("Record #", "int64", false),
            new("Offset", "string", false),
            new("Bytes", "int64", false),
            new("CRC32C", "string", false),
            new("Decoded Features (tf.train.Example)", "string", false)
        };

        int actual = (int)Math.Max(0, Math.Min(rowCount, _index.Count - startRow));
        var rows = new List<object?[]>(actual);

        for (int i = 0; i < actual; i++)
        {
            ct.ThrowIfCancellationRequested();
            long idx = startRow + i;
            var (offset, len, crcOk) = _index[(int)idx];
            string preview;
            if (_editedPayloads.TryGetValue(idx, out var edited))
            {
                preview = DecodeExampleSummary(edited);
            }
            else
            {
                int mapLen = (int)Math.Min(len, 65536);
                preview = _mapped.WithMappedSpan(offset + 12, mapLen, DecodeExampleSummary);
            }
            rows.Add(new object?[] { idx, $"0x{offset:X}", len, crcOk ? "OK" : "FAIL", preview });
        }

        return Task.FromResult(new TabularPage
        {
            TotalRows = _index.Count,
            StartRow = startRow,
            Columns = cols,
            Rows = rows
        });
    }

    private static string DecodeExampleSummary(ReadOnlySpan<byte> payload)
    {
        try
        {
            var fields = ProtobufWireDecoder.DecodeMessage(payload, maxFields: 64);
            var sb = new StringBuilder();
            // tf.train.Example: field 1 = Features; Features: field 1 = map<string, Feature>
            foreach (var f in fields)
            {
                if (f.FieldNumber == 1 && f.BytesValue is { Length: > 0 } featuresBytes)
                {
                    var mapEntries = ProtobufWireDecoder.DecodeMessage(featuresBytes, maxFields: 64);
                    foreach (var entry in mapEntries)
                    {
                        if (entry.FieldNumber == 1 && entry.BytesValue is { Length: > 0 } kvBytes)
                        {
                            var kv = ProtobufWireDecoder.DecodeMessage(kvBytes, maxFields: 8);
                            string key = kv.FirstOrDefault(x => x.FieldNumber == 1)?.StringValue ?? "?";
                            if (sb.Length > 0) sb.Append(" | ");
                            sb.Append(key).Append('=').Append(SummarizeFeature(kv.FirstOrDefault(x => x.FieldNumber == 2)?.BytesValue));
                            if (sb.Length > 240) return sb.ToString() + "...";
                        }
                    }
                }
            }
            return sb.Length > 0 ? sb.ToString() : $"<{payload.Length} bytes raw protobuf>";
        }
        catch
        {
            return $"<{payload.Length} bytes binary>";
        }
    }

    private static string SummarizeFeature(byte[]? featureBytes)
    {
        if (featureBytes is null || featureBytes.Length == 0) return "empty";
        var parts = ProtobufWireDecoder.DecodeMessage(featureBytes, maxFields: 4);
        var p = parts.FirstOrDefault();
        if (p is null) return "empty";
        return p.FieldNumber switch
        {
            1 => $"bytes[{p.BytesValue?.Length ?? 0}]",
            2 => $"float[{((p.BytesValue?.Length ?? 0) / 4)}]",
            3 => $"int64[{p.VarintValue}]",
            _ => "feature"
        };
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
    {
        var nodes = new List<TreeNodeItem>();
        int limit = Math.Min(_index.Count, 100);
        for (int i = 0; i < limit; i++)
        {
            var (offset, len, crcOk) = _index[i];
            var node = new TreeNodeItem
            {
                Key = $"Record[{i}]",
                Value = $"{len} bytes (CRC {(crcOk ? "OK" : "FAIL")})",
                TypeName = "tf.train.Example"
            };
            _mapped.WithMappedSpan(offset + 12, (int)Math.Min(len, 131072), span =>
            {
                foreach (var pf in ProtobufWireDecoder.DecodeMessage(span, 64))
                    node.Children.Add(ProtobufWireDecoder.ToTreeNode(pf));
            });
            nodes.Add(node);
        }
        return Task.FromResult<IReadOnlyList<TreeNodeItem>>(nodes);
    }

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default) => Task.CompletedTask;

    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default)
        => throw new NotSupportedException();

    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default)
        => throw new NotSupportedException();

    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default)
    {
        string dest = targetPath ?? _mapped.FilePath;
        string tmp = dest + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            Span<byte> lenBuf = stackalloc byte[8];
            Span<byte> crcBuf = stackalloc byte[4];
            for (int i = 0; i < _index.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                byte[] payload;
                if (_editedPayloads.TryGetValue(i, out var ed))
                {
                    payload = ed;
                }
                else
                {
                    var (off, len, _) = _index[i];
                    payload = new byte[len];
                    _mapped.ReadBytes(off + 12, payload);
                }

                BinaryPrimitives.WriteUInt64LittleEndian(lenBuf, (ulong)payload.Length);
                fs.Write(lenBuf);
                BinaryPrimitives.WriteUInt32LittleEndian(crcBuf, Crc32C.ComputeMasked(lenBuf));
                fs.Write(crcBuf);
                fs.Write(payload);
                BinaryPrimitives.WriteUInt32LittleEndian(crcBuf, Crc32C.ComputeMasked(payload));
                fs.Write(crcBuf);
            }
        }
        File.Move(tmp, dest, overwrite: true);
        _editedPayloads.Clear();
        return Task.CompletedTask;
    }

    public void Dispose() => _mapped.Dispose();
}
