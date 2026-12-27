using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using DataViewer.Core.Memory;
using DataViewer.Core.Models;

namespace DataViewer.Core.Formats.Text;

/// <summary>
/// Handles JSON (including package-lock.json, .cdx.json, .spdx.json, .sarif, .cyjs, .geojson),
/// JSONL/NDJSON (section-wise line-indexed), and XML (.xml, .cdx.xml, .graphml, .gexf, .kml, .svg).
/// </summary>
public sealed class StructuredTextHandler : IDataFileSession
{
    public enum Kind { Json, Jsonl, Xml }

    private readonly string _path;
    private readonly Kind _kind;
    private readonly MappedFileWindow? _mapped;
    private readonly List<long> _lineOffsets = new() { 0 };
    private readonly List<TreeNodeItem> _tree = new();
    private readonly List<(string Path, string Type, string Value)> _flatRows = new();

    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => false;

    public StructuredTextHandler(string path, Kind kind, string formatLabel)
    {
        var sw = Stopwatch.StartNew();
        _path = path;
        _kind = kind;
        long size = new FileInfo(path).Length;

        if (kind == Kind.Jsonl)
        {
            _mapped = new MappedFileWindow(path);
            IndexLines();
        }
        else if (kind == Kind.Json)
        {
            using var fs = File.OpenRead(path);
            using var doc = JsonDocument.Parse(fs);
            BuildJsonTree("root", doc.RootElement, _tree, _flatRows, 0);
        }
        else
        {
            var xdoc = XDocument.Load(path);
            if (xdoc.Root is not null)
                BuildXmlTree(xdoc.Root, _tree, _flatRows, "");
        }

        sw.Stop();
        Summary = new FileSummary(
            Path: path,
            FormatName: formatLabel,
            Category: DataCategory.ColumnarAndDatabases,
            PreferredLayout: kind == Kind.Jsonl ? ViewLayoutKind.TabularGrid : ViewLayoutKind.TreeAndProperties,
            FileSizeBytes: size,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: true,
            SummaryText: kind == Kind.Jsonl
                ? $"Records: {_lineOffsets.Count:N0} | Size: {size:N0} B"
                : $"Nodes: {_flatRows.Count:N0} | Size: {size:N0} B"
        );
    }

    private void IndexLines()
    {
        if (_mapped is null || _mapped.Length == 0) return;
        byte[] buf = new byte[1024 * 1024];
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
                long next = pos + idx + nl + 1;
                if (next < _mapped.Length) _lineOffsets.Add(next);
                idx += nl + 1;
            }
            pos += read;
        }
    }

    private static void BuildJsonTree(string name, JsonElement el, List<TreeNodeItem> target, List<(string, string, string)> flat, int depth)
    {
        if (flat.Count >= 50_000) return;
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                var objNode = new TreeNodeItem { Key = name, TypeName = "Object", Value = "{...}" };
                foreach (var prop in el.EnumerateObject())
                {
                    if (depth < 4) BuildJsonTree(prop.Name, prop.Value, objNode.Children, flat, depth + 1);
                }
                target.Add(objNode);
                break;
            case JsonValueKind.Array:
                int len = el.GetArrayLength();
                var arrNode = new TreeNodeItem { Key = name, TypeName = $"Array[{len}]", Value = $"[{len} items]" };
                int idx = 0;
                foreach (var item in el.EnumerateArray())
                {
                    if (idx >= 200) break;
                    if (depth < 4) BuildJsonTree($"[{idx}]", item, arrNode.Children, flat, depth + 1);
                    idx++;
                }
                target.Add(arrNode);
                break;
            default:
                string val = el.ToString();
                target.Add(new TreeNodeItem { Key = name, Value = val, TypeName = el.ValueKind.ToString() });
                flat.Add((name, el.ValueKind.ToString(), val));
                break;
        }
    }

    private static void BuildXmlTree(XElement el, List<TreeNodeItem> target, List<(string, string, string)> flat, string prefix)
    {
        if (flat.Count >= 50_000) return;
        string path = string.IsNullOrEmpty(prefix) ? el.Name.LocalName : $"{prefix}/{el.Name.LocalName}";
        string attrs = string.Join(" ", el.Attributes().Select(a => $"{a.Name.LocalName}={a.Value}"));
        string val = el.HasElements ? attrs : (string.IsNullOrEmpty(attrs) ? el.Value.Trim() : $"{attrs} | {el.Value.Trim()}");

        var node = new TreeNodeItem { Key = el.Name.LocalName, Value = val, TypeName = "Element" };
        flat.Add((path, "XML", val));
        foreach (var child in el.Elements())
            BuildXmlTree(child, node.Children, flat, path);
        target.Add(node);
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DataEntryInfo>>(new[]
        {
            new DataEntryInfo("doc", Path.GetFileName(_path), _kind.ToString(), _kind == Kind.Jsonl ? _lineOffsets.Count : _flatRows.Count, new FileInfo(_path).Length)
        });

    public Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        if (_kind == Kind.Jsonl && _mapped is not null)
        {
            var cols = new List<ColumnSchema> { new("Line #", "int64", false), new("JSON Record", "string", false) };
            int actual = (int)Math.Max(0, Math.Min(rowCount, _lineOffsets.Count - startRow));
            var rows = new List<object?[]>(actual);
            for (int i = 0; i < actual; i++)
            {
                long lineIdx = startRow + i;
                long s = _lineOffsets[(int)lineIdx];
                long e = lineIdx + 1 < _lineOffsets.Count ? _lineOffsets[(int)lineIdx + 1] : _mapped.Length;
                int len = (int)Math.Min(e - s, 65536);
                byte[] buf = new byte[len];
                _mapped.ReadBytes(s, buf);
                rows.Add(new object?[] { lineIdx + 1, Encoding.UTF8.GetString(buf).TrimEnd('\r', '\n') });
            }
            return Task.FromResult(new TabularPage { TotalRows = _lineOffsets.Count, StartRow = startRow, Columns = cols, Rows = rows });
        }

        var fCols = new List<ColumnSchema> { new("#", "int64", false), new("Key / Path", "string", false), new("Type", "string", false), new("Value", "string", false) };
        int fActual = (int)Math.Max(0, Math.Min(rowCount, _flatRows.Count - startRow));
        var fRows = new List<object?[]>(fActual);
        for (int i = 0; i < fActual; i++)
        {
            var r = _flatRows[(int)startRow + i];
            fRows.Add(new object?[] { startRow + i, r.Path, r.Type, r.Value });
        }
        return Task.FromResult(new TabularPage { TotalRows = _flatRows.Count, StartRow = startRow, Columns = fCols, Rows = fRows });
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<TreeNodeItem>>(_tree);

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default) => Task.CompletedTask;
    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default) => throw new NotSupportedException();
    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default) => Task.CompletedTask;
    public void Dispose() => _mapped?.Dispose();
}
