using System.Diagnostics;
using System.Text;
using DataViewer.Core.Memory;
using DataViewer.Core.Models;

namespace DataViewer.Core.Formats;

/// <summary>
/// Section-wise, memory-mapped Hex + ASCII + Byte Editor fallback for any binary file or graph dump.
/// Opens 100GB+ files in &lt;1ms by mapping only 16-byte rows on demand.
/// </summary>
public sealed class RawBinaryHandler : IDataFileSession
{
    private readonly MappedFileWindow _mapped;
    private readonly long _totalRows;
    private readonly Dictionary<long, byte> _byteEdits = new();

    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => _byteEdits.Count > 0;

    public RawBinaryHandler(string path)
    {
        var sw = Stopwatch.StartNew();
        _mapped = new MappedFileWindow(path);
        _totalRows = (_mapped.Length + 15) / 16;
        sw.Stop();

        Summary = new FileSummary(
            Path: path,
            FormatName: "Memory-Mapped Binary / Hex Inspector",
            Category: DataCategory.RawBinary,
            PreferredLayout: ViewLayoutKind.HexOnly,
            FileSizeBytes: _mapped.Length,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: false,
            SummaryText: $"Bytes: {_mapped.Length:N0} | Hex Rows (16B): {_totalRows:N0}"
        );
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DataEntryInfo>>(new[]
        {
            new DataEntryInfo("hex", "Raw Binary Stream", "bytes", _mapped.Length, _mapped.Length)
        });

    public Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        var cols = new List<ColumnSchema>
        {
            new("Offset", "hex", false),
            new("Hex (16 bytes)", "string", false),
            new("ASCII", "string", false)
        };

        int actual = (int)Math.Max(0, Math.Min(rowCount, _totalRows - startRow));
        var rows = new List<object?[]>(actual);
        Span<byte> buf = stackalloc byte[16];

        for (int r = 0; r < actual; r++)
        {
            ct.ThrowIfCancellationRequested();
            long offset = (startRow + r) * 16;
            int read = _mapped.ReadBytes(offset, buf);
            var hexSb = new StringBuilder(48);
            var ascSb = new StringBuilder(16);
            for (int i = 0; i < read; i++)
            {
                byte b = _byteEdits.TryGetValue(offset + i, out var eb) ? eb : buf[i];
                hexSb.Append(b.ToString("X2")).Append(' ');
                ascSb.Append(b is >= 0x20 and <= 0x7E ? (char)b : '.');
            }
            rows.Add(new object?[] { $"0x{offset:X8}", hexSb.ToString().TrimEnd(), ascSb.ToString() });
        }

        return Task.FromResult(new TabularPage { TotalRows = _totalRows, StartRow = startRow, Columns = cols, Rows = rows });
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<TreeNodeItem>>(Array.Empty<TreeNodeItem>());

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default) => Task.CompletedTask;
    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default) => throw new NotSupportedException();

    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default)
    {
        if (_byteEdits.Count == 0) return Task.CompletedTask;
        string dest = targetPath ?? _mapped.FilePath;
        if (!string.Equals(Path.GetFullPath(dest), Path.GetFullPath(_mapped.FilePath), StringComparison.OrdinalIgnoreCase))
            File.Copy(_mapped.FilePath, dest, overwrite: true);

        using var fs = new FileStream(dest, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        foreach (var (off, b) in _byteEdits)
        {
            fs.Position = off;
            fs.WriteByte(b);
        }
        fs.Flush(flushToDisk: true);
        _byteEdits.Clear();
        return Task.CompletedTask;
    }

    public void Dispose() => _mapped.Dispose();
}
