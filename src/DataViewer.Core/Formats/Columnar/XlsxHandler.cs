using System.Diagnostics;
using System.IO.Compression;
using System.Xml.Linq;
using DataViewer.Core.Models;

namespace DataViewer.Core.Formats.Columnar;

/// <summary>
/// Zero-dependency native Excel (.xlsx) reader using ZIP + OpenXML sharedStrings &amp; worksheet XML.
/// </summary>
public sealed class XlsxHandler : IDataFileSession
{
    private readonly string _path;
    private readonly List<string> _sheetNames = new();
    private readonly Dictionary<string, (List<ColumnSchema> Cols, List<object?[]> Rows)> _sheets = new();

    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => false;

    public XlsxHandler(string path)
    {
        var sw = Stopwatch.StartNew();
        _path = path;
        long size = new FileInfo(path).Length;

        using var zip = ZipFile.OpenRead(path);
        var sharedStrings = LoadSharedStrings(zip);

        var sheetEntries = zip.Entries
            .Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) && e.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Name)
            .ToList();

        foreach (var se in sheetEntries)
        {
            string sName = Path.GetFileNameWithoutExtension(se.Name);
            _sheetNames.Add(sName);
            _sheets[sName] = ParseSheet(se, sharedStrings);
        }

        sw.Stop();
        long totalRows = _sheets.Values.Sum(s => (long)s.Rows.Count);
        Summary = new FileSummary(
            Path: path,
            FormatName: "Excel Workbook (.xlsx)",
            Category: DataCategory.ColumnarAndDatabases,
            PreferredLayout: ViewLayoutKind.TabularGrid,
            FileSizeBytes: size,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: true,
            SummaryText: $"Sheets: {_sheetNames.Count} | Total Rows: {totalRows:N0}"
        );
    }

    private static List<string> LoadSharedStrings(ZipArchive zip)
    {
        var list = new List<string>();
        var entry = zip.GetEntry("xl/sharedStrings.xml");
        if (entry is null) return list;
        using var s = entry.Open();
        var doc = XDocument.Load(s);
        foreach (var si in doc.Root?.Elements().Where(e => e.Name.LocalName == "si") ?? Enumerable.Empty<XElement>())
            list.Add(string.Concat(si.Descendants().Where(x => x.Name.LocalName == "t").Select(x => x.Value)));
        return list;
    }

    private static (List<ColumnSchema> Cols, List<object?[]> Rows) ParseSheet(ZipArchiveEntry entry, List<string> sharedStrings)
    {
        using var s = entry.Open();
        var doc = XDocument.Load(s);
        var rawRows = new List<List<string>>();
        int maxCols = 0;

        foreach (var rowEl in doc.Descendants().Where(e => e.Name.LocalName == "row"))
        {
            var cells = new List<string>();
            foreach (var c in rowEl.Elements().Where(e => e.Name.LocalName == "c"))
            {
                string? type = c.Attribute("t")?.Value;
                string val = c.Elements().FirstOrDefault(x => x.Name.LocalName == "v")?.Value
                             ?? c.Elements().FirstOrDefault(x => x.Name.LocalName == "is")?.Value
                             ?? "";
                if (type == "s" && int.TryParse(val, out int idx) && idx >= 0 && idx < sharedStrings.Count)
                    val = sharedStrings[idx];
                cells.Add(val);
            }
            maxCols = Math.Max(maxCols, cells.Count);
            rawRows.Add(cells);
        }

        var cols = new List<ColumnSchema> { new("Row #", "int64", false) };
        if (rawRows.Count > 0)
        {
            for (int c = 0; c < maxCols; c++)
            {
                string h = c < rawRows[0].Count && !string.IsNullOrWhiteSpace(rawRows[0][c]) ? rawRows[0][c] : $"Col{c}";
                cols.Add(new ColumnSchema(h, "string", false));
            }
        }

        var rows = new List<object?[]>();
        for (int r = 1; r < rawRows.Count; r++)
        {
            var arr = new object?[cols.Count];
            arr[0] = (long)(r - 1);
            for (int c = 0; c < maxCols && c < rawRows[r].Count; c++)
                arr[c + 1] = rawRows[r][c];
            rows.Add(arr);
        }
        return (cols, rows);
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DataEntryInfo>>(_sheetNames.Select(n =>
            new DataEntryInfo(n, n, "Worksheet", _sheets[n].Rows.Count, 0)).ToList());

    public Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        string key = _sheets.ContainsKey(entryId) ? entryId : (_sheetNames.FirstOrDefault() ?? "");
        if (string.IsNullOrEmpty(key)) return Task.FromResult(new TabularPage());
        var (cols, allRows) = _sheets[key];
        int actual = (int)Math.Max(0, Math.Min(rowCount, allRows.Count - startRow));
        return Task.FromResult(new TabularPage
        {
            TotalRows = allRows.Count,
            StartRow = startRow,
            Columns = cols,
            Rows = allRows.Skip((int)startRow).Take(actual).ToList()
        });
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<TreeNodeItem>>(_sheetNames.Select(s => new TreeNodeItem { Key = s, Value = $"{_sheets[s].Rows.Count:N0} rows", TypeName = "Worksheet" }).ToList());

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default) => Task.CompletedTask;
    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default) => throw new NotSupportedException();
    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default) => Task.CompletedTask;
    public void Dispose() { }
}
