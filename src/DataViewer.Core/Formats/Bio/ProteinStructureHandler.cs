using System.Diagnostics;
using DataViewer.Core.Memory;
using DataViewer.Core.Models;

namespace DataViewer.Core.Formats.Bio;

/// <summary>
/// Native Protein 3D Structure (.pdb / .cif / .mmcif) parser.
/// Extracts ATOM/HETATM coordinates (x, y, z, residue, chain, B-factor/pLDDT)
/// for Text/Table mode, Metadata mode, and 3D interactive projection mode.
/// </summary>
public sealed class ProteinStructureHandler : IDataFileSession
{
    public sealed record AtomRecord(int Serial, string AtomName, string ResName, string Chain, int ResSeq, float X, float Y, float Z, float BFactor, string Element);

    private readonly string _path;
    private readonly List<AtomRecord> _atoms = new();
    private readonly List<TreeNodeItem> _props = new();

    public IReadOnlyList<AtomRecord> Atoms => _atoms;
    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => false;

    public ProteinStructureHandler(string path)
    {
        var sw = Stopwatch.StartNew();
        _path = path;
        long size = new FileInfo(path).Length;

        foreach (string line in File.ReadLines(path))
        {
            if (line.StartsWith("HEADER", StringComparison.Ordinal) || line.StartsWith("TITLE", StringComparison.Ordinal))
                _props.Add(new TreeNodeItem { Key = line[..Math.Min(6, line.Length)].Trim(), Value = line[Math.Min(10, line.Length)..].Trim(), TypeName = "Header" });

            if ((line.StartsWith("ATOM  ", StringComparison.Ordinal) || line.StartsWith("HETATM", StringComparison.Ordinal)) && line.Length >= 54)
            {
                int.TryParse(line.AsSpan(6, 5), out int serial);
                string atom = line.Substring(12, 4).Trim();
                string res = line.Substring(17, 3).Trim();
                string chain = line.Length > 21 ? line.Substring(21, 1).Trim() : "A";
                int.TryParse(line.AsSpan(22, 4), out int resSeq);
                float.TryParse(line.AsSpan(30, 8), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out float x);
                float.TryParse(line.AsSpan(38, 8), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out float y);
                float.TryParse(line.AsSpan(46, 8), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out float z);
                float bfac = line.Length >= 66 && float.TryParse(line.AsSpan(60, 6), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out float bf) ? bf : 0f;
                string elem = line.Length >= 78 ? line.Substring(76, 2).Trim() : atom[..1];
                _atoms.Add(new AtomRecord(serial, atom, res, chain, resSeq, x, y, z, bfac, elem));
            }
        }

        sw.Stop();
        var chains = _atoms.Select(a => a.Chain).Distinct().ToArray();
        _props.Add(new TreeNodeItem { Key = "AtomCount", Value = _atoms.Count.ToString("N0"), TypeName = "int" });
        _props.Add(new TreeNodeItem { Key = "Chains", Value = string.Join(", ", chains), TypeName = "string" });

        Summary = new FileSummary(
            Path: path,
            FormatName: "Protein 3D Structure (.pdb)",
            Category: DataCategory.ArraysAndTensors,
            PreferredLayout: ViewLayoutKind.TabularGrid,
            FileSizeBytes: size,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: true,
            SummaryText: $"Atoms: {_atoms.Count:N0} | Chains: {string.Join(",", chains)}"
        );
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DataEntryInfo>>(new[]
        {
            new DataEntryInfo("atoms", "3D Atom Coordinates", "PDB", _atoms.Count, new FileInfo(_path).Length)
        });

    public Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        var cols = new List<ColumnSchema>
        {
            new("Serial", "int32", false),
            new("Atom", "string", false),
            new("Residue", "string", false),
            new("Chain", "string", false),
            new("ResSeq", "int32", false),
            new("X", "float32", false),
            new("Y", "float32", false),
            new("Z", "float32", false),
            new("B-Factor/pLDDT", "float32", false),
            new("Element", "string", false)
        };
        int actual = (int)Math.Max(0, Math.Min(rowCount, _atoms.Count - startRow));
        var rows = new List<object?[]>(actual);
        for (int i = 0; i < actual; i++)
        {
            var a = _atoms[(int)startRow + i];
            rows.Add(new object?[] { a.Serial, a.AtomName, a.ResName, a.Chain, a.ResSeq, a.X, a.Y, a.Z, a.BFactor, a.Element });
        }
        return Task.FromResult(new TabularPage { TotalRows = _atoms.Count, StartRow = startRow, Columns = cols, Rows = rows });
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<TreeNodeItem>>(_props);

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default) => Task.CompletedTask;
    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default) => throw new NotSupportedException();
    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default) => Task.CompletedTask;
    public void Dispose() { }
}
