using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using DataViewer.Core.Models;

namespace DataViewer.Core.Formats.Models;

/// <summary>
/// Safe, non-executing Pickle (protocols 0-5) opcode inspector &amp; PyTorch (.pt/.pth) ZIP+Pickle reader.
/// Never executes arbitrary Python code (safe against malicious pickles).
/// </summary>
public sealed class PickleCheckpointHandler : IDataFileSession
{
    private readonly string _path;
    private readonly long _fileSize;
    private readonly bool _isZipCheckpoint;
    private readonly List<DataEntryInfo> _entries = new();
    private readonly List<TreeNodeItem> _tree = new();

    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => false;

    public PickleCheckpointHandler(string path, string formatLabel)
    {
        var sw = Stopwatch.StartNew();
        _path = path;
        _fileSize = new FileInfo(path).Length;

        Span<byte> magic = stackalloc byte[4];
        using (var fs = File.OpenRead(path))
            fs.Read(magic);

        _isZipCheckpoint = magic[0] == 0x50 && magic[1] == 0x4B && magic[2] == 0x03 && magic[3] == 0x04;

        if (_isZipCheckpoint)
        {
            using var zip = ZipFile.OpenRead(path);
            foreach (var e in zip.Entries)
            {
                _entries.Add(new DataEntryInfo(e.FullName, e.Name, e.Name.EndsWith(".pkl") ? "Pickle" : "TensorBlob", null, e.Length));
                if (e.Name.EndsWith("data.pkl", StringComparison.OrdinalIgnoreCase))
                {
                    using var s = e.Open();
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    _tree.AddRange(SafeDisassemblePickle(ms.ToArray(), maxItems: 500));
                }
            }
        }
        else
        {
            byte[] buf = new byte[Math.Min(_fileSize, 4_000_000)];
            using (var fs = File.OpenRead(path))
                fs.ReadExactly(buf);
            _tree.AddRange(SafeDisassemblePickle(buf, maxItems: 500));
            _entries.Add(new DataEntryInfo("pickle", Path.GetFileName(path), "Pickle Stream", _tree.Count, _fileSize));
        }

        sw.Stop();
        Summary = new FileSummary(
            Path: path,
            FormatName: formatLabel,
            Category: formatLabel.Contains("Graph", StringComparison.OrdinalIgnoreCase)
                ? DataCategory.GraphAndSparseBinaries
                : DataCategory.ModelWeightsAndGraphs,
            PreferredLayout: ViewLayoutKind.TreeAndProperties,
            FileSizeBytes: _fileSize,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: true,
            SummaryText: _isZipCheckpoint
                ? $"PyTorch ZIP Checkpoint | {_entries.Count} archive entries | Safe Pickle VM"
                : $"Safe Pickle Inspector | {_tree.Count} extracted symbols/keys"
        );
    }

    private static List<TreeNodeItem> SafeDisassemblePickle(ReadOnlySpan<byte> data, int maxItems)
    {
        var items = new List<TreeNodeItem>();
        int pos = 0;
        while (pos < data.Length && items.Count < maxItems)
        {
            byte op = data[pos++];
            switch (op)
            {
                case 0x80: // PROTO
                    if (pos < data.Length)
                        items.Add(new TreeNodeItem { Key = "PROTO", Value = $"Protocol v{data[pos++]}", TypeName = "opcode" });
                    break;
                case 0x8C: // SHORT_BINUNICODE
                    if (pos < data.Length)
                    {
                        int len = data[pos++];
                        if (pos + len <= data.Length)
                        {
                            string s = Encoding.UTF8.GetString(data.Slice(pos, len));
                            pos += len;
                            items.Add(new TreeNodeItem { Key = "STR", Value = s, TypeName = "unicode" });
                        }
                    }
                    break;
                case 0x8D: // BINUNICODE8
                    if (pos + 8 <= data.Length)
                    {
                        long len = (long)BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(pos, 8));
                        pos += 8;
                        int take = (int)Math.Min(len, Math.Min(256, data.Length - pos));
                        string s = Encoding.UTF8.GetString(data.Slice(pos, take));
                        pos = (int)Math.Min(data.Length, pos + len);
                        items.Add(new TreeNodeItem { Key = "STR8", Value = s, TypeName = "unicode" });
                    }
                    break;
                case 0x58: // BINUNICODE
                    if (pos + 4 <= data.Length)
                    {
                        int len = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4));
                        pos += 4;
                        int take = Math.Max(0, Math.Min(len, Math.Min(256, data.Length - pos)));
                        string s = Encoding.UTF8.GetString(data.Slice(pos, take));
                        pos = Math.Min(data.Length, pos + Math.Max(0, len));
                        items.Add(new TreeNodeItem { Key = "BINUNICODE", Value = s, TypeName = "unicode" });
                    }
                    break;
                case 0x2E: // STOP
                    return items;
            }
        }
        return items;
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DataEntryInfo>>(_entries);

    public Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        if (_isZipCheckpoint)
        {
            var cols = new List<ColumnSchema> { new("#", "int64", false), new("Archive Entry", "string", false), new("Type", "string", false), new("Bytes", "int64", false) };
            int actual = (int)Math.Max(0, Math.Min(rowCount, _entries.Count - startRow));
            var rows = new List<object?[]>(actual);
            for (int i = 0; i < actual; i++)
            {
                var e = _entries[(int)startRow + i];
                rows.Add(new object?[] { startRow + i, e.Id, e.TypeInfo, e.ByteSize });
            }
            return Task.FromResult(new TabularPage { TotalRows = _entries.Count, StartRow = startRow, Columns = cols, Rows = rows });
        }

        var pCols = new List<ColumnSchema> { new("#", "int64", false), new("Opcode/Key", "string", false), new("Value", "string", false) };
        int pActual = (int)Math.Max(0, Math.Min(rowCount, _tree.Count - startRow));
        var pRows = new List<object?[]>(pActual);
        for (int i = 0; i < pActual; i++)
        {
            var t = _tree[(int)startRow + i];
            pRows.Add(new object?[] { startRow + i, t.Key, t.Value });
        }
        return Task.FromResult(new TabularPage { TotalRows = _tree.Count, StartRow = startRow, Columns = pCols, Rows = pRows });
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<TreeNodeItem>>(_tree);

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default) => Task.CompletedTask;
    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default) => throw new NotSupportedException();
    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default) => Task.CompletedTask;
    public void Dispose() { }
}
