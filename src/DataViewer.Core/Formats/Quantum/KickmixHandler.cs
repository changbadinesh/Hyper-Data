using System.Diagnostics;
using DataViewer.Core.Models;

namespace DataViewer.Core.Formats.Quantum;

/// <summary>
/// IDataFileSession for Kickmix Quantum Circuit files (.kmb binary &amp; .kmx text).
/// Supports section-wise gate paging, .kmx view/edit, graphical circuit editing/reconnection,
/// saving (.kmb or .kmx), and exporting (.kmx, .qasm, .json, .svg).
/// </summary>
public sealed class KickmixHandler : IDataFileSession
{
    private readonly string _path;
    private readonly bool _isKmx;
    private bool _dirty;

    public KickmixCircuit Circuit { get; private set; }
    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => _dirty;

    public KickmixHandler(string path, bool isKmx, bool isQasm = false)
    {
        var sw = Stopwatch.StartNew();
        _path = path;
        _isKmx = isKmx;

        if (isQasm)
            Circuit = QasmParser.Parse(File.ReadAllText(path));
        else if (isKmx)
            Circuit = KickmixCircuit.ParseKmx(File.ReadAllText(path));
        else
            Circuit = KickmixCircuit.ParseKmb(File.ReadAllBytes(path));

        sw.Stop();
        long size = new FileInfo(path).Length;
        Summary = new FileSummary(
            Path: path,
            FormatName: isQasm ? "OpenQASM Quantum Circuit (.qasm)" : isKmx ? "Kickmix Quantum Circuit (.kmx)" : "Kickmix Quantum Circuit Binary (.kmb)",
            Category: DataCategory.GraphAndSparseBinaries,
            PreferredLayout: ViewLayoutKind.TabularGrid,
            FileSizeBytes: size,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: false,
            SummaryText: $"Qubits: {Circuit.QubitCount} | Gates/Ops: {Circuit.Ops.Count:N0} | Annotations: {Circuit.Ops.Count(o => o.Opcode == 0x06):N0}"
        );
    }

    public void MarkDirty() => _dirty = true;

    public void ReplaceFromKmx(string kmxText)
    {
        var parsed = KickmixCircuit.ParseKmx(kmxText);
        parsed.MagicHash = Circuit.MagicHash;
        parsed.Flags = Circuit.Flags;
        parsed.RawHeaderSuffix = Circuit.RawHeaderSuffix;
        Circuit = parsed;
        _dirty = true;
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
    {
        return Task.FromResult<IReadOnlyList<DataEntryInfo>>(new[]
        {
            new DataEntryInfo("circuit", "Quantum Circuit Ops", _isKmx ? "KMX" : "KMB", Circuit.Ops.Count, new FileInfo(_path).Length, $"{Circuit.QubitCount} qubits")
        });
    }

    public Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        var cols = new List<ColumnSchema>
        {
            new("Gate #", "int64", false),
            new("Gate", "string", true),
            new("Opcode", "string", false),
            new("Q0", "int32", true),
            new("Q1", "int32", true),
            new("Q2", "int32", true),
            new("KMX / Annotation", "string", false)
        };

        int actual = (int)Math.Max(0, Math.Min(rowCount, Circuit.Ops.Count - startRow));
        var rows = new List<object?[]>(actual);
        for (int i = 0; i < actual; i++)
        {
            var g = Circuit.Ops[(int)startRow + i];
            rows.Add(new object?[]
            {
                g.Index,
                g.GateName,
                $"0x{g.Opcode:X2}",
                g.Q0?.ToString() ?? "",
                g.Q1?.ToString() ?? "",
                g.Q2?.ToString() ?? "",
                g.ToKmxLine()
            });
        }

        return Task.FromResult(new TabularPage
        {
            TotalRows = Circuit.Ops.Count,
            StartRow = startRow,
            Columns = cols,
            Rows = rows
        });
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
    {
        var nodes = new List<TreeNodeItem>
        {
            new() { Key = "Qubits", Value = Circuit.QubitCount.ToString(), TypeName = "int" },
            new() { Key = "TotalOps", Value = Circuit.Ops.Count.ToString("N0"), TypeName = "int" }
        };
        var gateCounts = Circuit.Ops.GroupBy(o => o.GateName).OrderByDescending(g => g.Count());
        var histNode = new TreeNodeItem { Key = "Gate Breakdown", TypeName = "Stats" };
        foreach (var grp in gateCounts)
            histNode.Children.Add(new TreeNodeItem { Key = grp.Key, Value = grp.Count().ToString("N0"), TypeName = "count" });
        nodes.Add(histNode);
        return Task.FromResult<IReadOnlyList<TreeNodeItem>>(nodes);
    }

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default)
    {
        if (edit.Row < 0 || edit.Row >= Circuit.Ops.Count) return Task.CompletedTask;
        var g = Circuit.Ops[(int)edit.Row];
        string val = edit.NewValue?.ToString()?.Trim() ?? "";

        switch (edit.Column)
        {
            case 1:
                g.GateName = val.ToUpperInvariant();
                g.Opcode = KickmixCircuit.NameToOpcode(g.GateName, out int arity);
                g.Arity = arity;
                break;
            case 3:
                g.Q0 = int.TryParse(val, out int q0) ? q0 : null;
                break;
            case 4:
                g.Q1 = int.TryParse(val, out int q1) ? q1 : null;
                break;
            case 5:
                g.Q2 = int.TryParse(val, out int q2) ? q2 : null;
                break;
        }
        _dirty = true;
        return Task.CompletedTask;
    }

    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default) => throw new NotSupportedException();

    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default)
    {
        string dest = targetPath ?? _path;
        string ext = Path.GetExtension(dest).ToLowerInvariant();
        if (ext == ".kmx")
            File.WriteAllText(dest, Circuit.ToKmxText());
        else if (ext == ".qasm")
            File.WriteAllText(dest, Circuit.ToOpenQasm());
        else if (ext == ".json")
            File.WriteAllText(dest, Circuit.ToJson());
        else if (ext == ".svg")
            File.WriteAllText(dest, Circuit.ToSvg(0, Math.Min(Circuit.Ops.Count, 120)));
        else
            File.WriteAllBytes(dest, Circuit.ToKmbBytes());

        _dirty = false;
        return Task.CompletedTask;
    }

    public void Dispose() { }
}
