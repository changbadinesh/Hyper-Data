using System.Buffers.Binary;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using DataViewer.Core.Models;

namespace DataViewer.Core.Formats.Archives;

/// <summary>
/// Native Archive inspector for .zip, .tar / .tar.gz / .tgz, and .7z (header).
/// </summary>
public sealed class ArchiveHandler : IDataFileSession
{
    public enum ArchiveKind { Zip, Tar, SevenZip }

    private readonly string _path;
    private readonly List<(string Name, long Uncompressed, long Compressed, string Info)> _entries = new();

    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => false;

    public ArchiveHandler(string path, ArchiveKind kind)
    {
        var sw = Stopwatch.StartNew();
        _path = path;
        long fileSize = new FileInfo(path).Length;

        if (kind == ArchiveKind.Zip)
        {
            using var zip = ZipFile.OpenRead(path);
            foreach (var e in zip.Entries)
                _entries.Add((e.FullName, e.Length, e.CompressedLength, e.LastWriteTime.ToString("u")));
        }
        else if (kind == ArchiveKind.Tar)
        {
            using var fs = File.OpenRead(path);
            Stream s = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)
                ? new GZipStream(fs, CompressionMode.Decompress)
                : fs;
            using var tar = new TarReader(s);
            while (tar.GetNextEntry() is { } entry)
                _entries.Add((entry.Name, entry.Length, entry.Length, entry.EntryType.ToString()));
        }
        else
        {
            byte[] hdr = new byte[Math.Min(32, fileSize)];
            using (var fs = File.OpenRead(path)) fs.ReadExactly(hdr);
            if (hdr.Length >= 32)
            {
                ulong nextOff = BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(12, 8));
                ulong nextSize = BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(20, 8));
                _entries.Add(("7z StartHeader", (long)nextSize, fileSize, $"v{hdr[6]}.{hdr[7]} | NextHeader @ 0x{nextOff:X}"));
            }
        }

        sw.Stop();
        Summary = new FileSummary(
            Path: path,
            FormatName: kind switch { ArchiveKind.Zip => "ZIP Archive (.zip)", ArchiveKind.Tar => "TAR Archive (.tar/.tgz)", _ => "7-Zip Archive (.7z)" },
            Category: DataCategory.RawBinary,
            PreferredLayout: ViewLayoutKind.TabularGrid,
            FileSizeBytes: fileSize,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: true,
            SummaryText: $"Entries: {_entries.Count:N0} | Archive Size: {fileSize:N0} B"
        );
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DataEntryInfo>>(new[]
        {
            new DataEntryInfo("entries", "Archive Contents", "Archive", _entries.Count, new FileInfo(_path).Length)
        });

    public Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        var cols = new List<ColumnSchema>
        {
            new("#", "int64", false),
            new("Entry Path", "string", false),
            new("Uncompressed (B)", "int64", false),
            new("Compressed (B)", "int64", false),
            new("Info", "string", false)
        };
        int actual = (int)Math.Max(0, Math.Min(rowCount, _entries.Count - startRow));
        var rows = new List<object?[]>(actual);
        for (int i = 0; i < actual; i++)
        {
            var e = _entries[(int)startRow + i];
            rows.Add(new object?[] { startRow + i, e.Name, e.Uncompressed, e.Compressed, e.Info });
        }
        return Task.FromResult(new TabularPage { TotalRows = _entries.Count, StartRow = startRow, Columns = cols, Rows = rows });
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<TreeNodeItem>>(_entries.Take(200).Select(e => new TreeNodeItem { Key = e.Name, Value = $"{e.Uncompressed:N0} B", TypeName = e.Info }).ToList());

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default) => Task.CompletedTask;
    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default) => throw new NotSupportedException();
    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default) => Task.CompletedTask;
    public void Dispose() { }
}
