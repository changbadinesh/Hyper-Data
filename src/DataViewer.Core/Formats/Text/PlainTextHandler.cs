using System.Diagnostics;
using System.Text;
using DataViewer.Core.Memory;
using DataViewer.Core.Models;

namespace DataViewer.Core.Formats.Text;

/// <summary>
/// Section-wise, memory-mapped Plain Text / Config / Graph-Text / Embedding (.txt, .yaml, .yml, .toml, .dot, .gml, .vec, .obj, .wkt, .lock, .spdx) handler.
/// Indexes newline offsets lazily so multi-GB text/embedding files open without hanging.
/// </summary>
public sealed class PlainTextHandler : IDataFileSession
{
    private MappedFileWindow _mapped;
    private readonly List<long> _lineOffsets = new() { 0 };
    private readonly Dictionary<long, string> _lineEdits = new();
    private readonly bool _isVec;

    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => _lineEdits.Count > 0;

    public PlainTextHandler(string path, string formatLabel, bool isVec = false)
    {
        var sw = Stopwatch.StartNew();
        _mapped = new MappedFileWindow(path);
        _isVec = isVec;
        IndexLines();
        sw.Stop();

        Summary = new FileSummary(
            Path: path,
            FormatName: formatLabel,
            Category: DataCategory.RawBinary,
            PreferredLayout: ViewLayoutKind.TabularGrid,
            FileSizeBytes: _mapped.Length,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: false,
            SummaryText: $"Lines: {_lineOffsets.Count:N0} | Size: {_mapped.Length:N0} B"
        );
    }

    private void IndexLines()
    {
        if (_mapped.Length == 0) return;
        const int chunkSize = 1024 * 1024;
        byte[] buf = new byte[chunkSize];
        long pos = 0;
        while (pos < _mapped.Length)
        {
            int read = _mapped.ReadBytes(pos, buf);
            if (read == 0) break;
            var span = buf.AsSpan(0, read);
            int idx = 0;
            while (true)
            {
                int nl = span[idx..].IndexOf((byte)'\n');
                if (nl < 0) break;
                long nextLineStart = pos + idx + nl + 1;
                if (nextLineStart < _mapped.Length)
                    _lineOffsets.Add(nextLineStart);
                idx += nl + 1;
            }
            pos += read;
        }
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DataEntryInfo>>(new[]
        {
            new DataEntryInfo("lines", Path.GetFileName(_mapped.FilePath), _isVec ? "Text Vectors" : "Text Lines", _lineOffsets.Count, _mapped.Length)
        });

    public Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        var cols = _isVec
            ? new List<ColumnSchema> { new("Line #", "int64", false), new("Token", "string", false), new("Vector Preview", "string", true) }
            : new List<ColumnSchema> { new("Line #", "int64", false), new("Content", "string", true) };

        int actual = (int)Math.Max(0, Math.Min(rowCount, _lineOffsets.Count - startRow));
        var rows = new List<object?[]>(actual);

        for (int i = 0; i < actual; i++)
        {
            ct.ThrowIfCancellationRequested();
            long lineIdx = startRow + i;
            string text = _lineEdits.TryGetValue(lineIdx, out var ed) ? ed : ReadLine((int)lineIdx);

            if (_isVec)
            {
                int sp = text.IndexOf(' ');
                string tok = sp > 0 ? text[..sp] : text;
                string vec = sp > 0 ? text[(sp + 1)..] : "";
                if (vec.Length > 120) vec = vec[..120] + "...";
                rows.Add(new object?[] { lineIdx + 1, tok, vec });
            }
            else
            {
                rows.Add(new object?[] { lineIdx + 1, text });
            }
        }

        return Task.FromResult(new TabularPage { TotalRows = _lineOffsets.Count, StartRow = startRow, Columns = cols, Rows = rows });
    }

    private string ReadLine(int lineIdx)
    {
        long start = _lineOffsets[lineIdx];
        long end = lineIdx + 1 < _lineOffsets.Count ? _lineOffsets[lineIdx + 1] : _mapped.Length;
        int len = (int)Math.Min(end - start, 65536);
        if (len <= 0) return string.Empty;
        byte[] buf = new byte[len];
        _mapped.ReadBytes(start, buf);
        return Encoding.UTF8.GetString(buf).TrimEnd('\r', '\n');
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
    {
        var nodes = new List<TreeNodeItem>();
        int take = Math.Min(_lineOffsets.Count, 100);
        for (int i = 0; i < take; i++)
        {
            string line = ReadLine(i);
            if (string.IsNullOrWhiteSpace(line)) continue;
            nodes.Add(new TreeNodeItem { Key = $"L{i + 1}", Value = line.Length > 120 ? line[..120] + "..." : line, TypeName = "line" });
        }
        return Task.FromResult<IReadOnlyList<TreeNodeItem>>(nodes);
    }

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default)
    {
        if (edit.Column >= 1)
            _lineEdits[edit.Row] = edit.NewValue?.ToString() ?? "";
        return Task.CompletedTask;
    }

    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default) => throw new NotSupportedException();

    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default)
    {
        string dest = targetPath ?? _mapped.FilePath;
        string tmp = dest + ".tmp";
        using (var sw = new StreamWriter(tmp, false, new UTF8Encoding(false)))
        {
            for (int i = 0; i < _lineOffsets.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                string line = _lineEdits.TryGetValue(i, out var ed) ? ed : ReadLine(i);
                sw.WriteLine(line);
            }
        }
        bool inPlace = string.Equals(Path.GetFullPath(dest), Path.GetFullPath(_mapped.FilePath), StringComparison.OrdinalIgnoreCase);
        if (inPlace)
            _mapped.Dispose();

        File.Move(tmp, dest, overwrite: true);

        if (inPlace)
        {
            _mapped = new MappedFileWindow(dest);
            _lineOffsets.Clear();
            _lineOffsets.Add(0);
            IndexLines();
        }
        _lineEdits.Clear();
        return Task.CompletedTask;
    }

    public void Dispose() => _mapped.Dispose();
}
