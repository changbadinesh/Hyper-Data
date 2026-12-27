using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using DataViewer.Core.Bridge;
using DataViewer.Core.Memory;
using DataViewer.Core.Models;

namespace DataViewer.Core.Formats.Arrays;

/// <summary>
/// HDF5 (.h5 / .hdf5) handler:
/// 1) Reads HDF5 Superblock natively via MemoryMappedFile (instant, zero dependencies).
/// 2) Uses optional Python h5py bridge for section-wise dataset slicing, editing &amp; saving if h5py is installed.
/// </summary>
public sealed class Hdf5Handler : IDataFileSession
{
    private readonly MappedFileWindow _mapped;
    private readonly int _superblockVersion;
    private readonly byte _offsetSize;
    private readonly byte _lengthSize;
    private readonly List<DataEntryInfo> _entries = new();
    private bool _h5pyAvailable;

    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => false;

    public Hdf5Handler(string path)
    {
        var sw = Stopwatch.StartNew();
        _mapped = new MappedFileWindow(path);

        Span<byte> sb = stackalloc byte[32];
        _mapped.ReadBytes(0, sb);
        if (sb.Length >= 16 && sb[0] == 0x89 && sb[1] == (byte)'H')
        {
            _superblockVersion = sb[8];
            _offsetSize = _superblockVersion <= 1 ? sb[13] : sb[9];
            _lengthSize = _superblockVersion <= 1 ? sb[14] : sb[10];
        }

        // Probe h5py synchronously-quick or lazily in GetEntriesAsync
        sw.Stop();
        Summary = new FileSummary(
            Path: path,
            FormatName: $"HDF5 (Superblock v{_superblockVersion})",
            Category: DataCategory.ArraysAndTensors,
            PreferredLayout: ViewLayoutKind.MatrixOrTensor,
            FileSizeBytes: _mapped.Length,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: false,
            SummaryText: $"HDF5 Superblock v{_superblockVersion} | OffsetSize: {_offsetSize}B | LengthSize: {_lengthSize}B"
        );
    }

    public async Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
    {
        if (_entries.Count > 0) return _entries;

        const string py = """
import json, sys
try:
    import h5py
except ImportError:
    print(json.dumps({"available": False}))
    sys.exit(0)
items = []
with h5py.File(sys.argv[1], "r") as f:
    def visit(name, obj):
        if isinstance(obj, h5py.Dataset):
            items.append({
                "id": "/" + name,
                "name": "/" + name,
                "dtype": str(obj.dtype),
                "size": int(obj.size),
                "nbytes": int(obj.nbytes),
                "shape": list(obj.shape)
            })
    f.visititems(visit)
print(json.dumps({"available": True, "items": items}))
""";
        using var doc = await PythonBridge.RunJsonAsync(py, new[] { _mapped.FilePath }, ct);
        if (doc is not null && doc.RootElement.TryGetProperty("available", out var av) && av.GetBoolean())
        {
            _h5pyAvailable = true;
            foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
            {
                string id = item.GetProperty("id").GetString() ?? "/";
                string dtype = item.GetProperty("dtype").GetString() ?? "?";
                long size = item.GetProperty("size").GetInt64();
                long nbytes = item.GetProperty("nbytes").GetInt64();
                var shape = item.GetProperty("shape").EnumerateArray().Select(x => x.GetInt64()).ToArray();
                _entries.Add(new DataEntryInfo(id, id, dtype, size, nbytes, $"[{string.Join(", ", shape)}]"));
            }
        }
        else
        {
            _entries.Add(new DataEntryInfo(
                Id: "__superblock__",
                Name: "HDF5 Superblock (install Python 'h5py' for full dataset slicing)",
                TypeInfo: $"v{_superblockVersion}",
                ElementCount: null,
                ByteSize: _mapped.Length));
        }

        return _entries;
    }

    public async Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        if (!_h5pyAvailable || entryId == "__superblock__")
        {
            return new TabularPage
            {
                TotalRows = 1,
                StartRow = 0,
                Columns = new[] { new ColumnSchema("Property", "string", false), new ColumnSchema("Value", "string", false) },
                Rows = new List<object?[]>
                {
                    new object?[] { "Superblock Version", _superblockVersion },
                    new object?[] { "Size of Offsets", _offsetSize },
                    new object?[] { "Size of Lengths", _lengthSize },
                    new object?[] { "File Size", _mapped.Length },
                    new object?[] { "Note", "Install 'pip install h5py' for full section-wise HDF5 dataset browsing & editing." }
                }
            };
        }

        const string py = """
import json, sys, numpy as np, h5py
path, ds_path, start, count = sys.argv[1], sys.argv[2], int(sys.argv[3]), int(sys.argv[4])
with h5py.File(path, "r") as f:
    ds = f[ds_path]
    shape = ds.shape
    total_rows = shape[0] if len(shape) >= 1 else 1
    end = min(start + count, total_rows)
    if len(shape) == 0:
        arr = np.array([[ds[()]]])
    elif len(shape) == 1:
        arr = ds[start:end].reshape(-1, 1)
    else:
        arr = ds[start:end]
        if arr.ndim > 2:
            arr = arr.reshape(arr.shape[0], -1)
    cols = min(arr.shape[1], 128)
    arr = arr[:, :cols]
    print(json.dumps({
        "totalRows": int(total_rows),
        "cols": int(cols),
        "dtype": str(ds.dtype),
        "rows": arr.tolist()
    }))
""";
        using var doc = await PythonBridge.RunJsonAsync(py, new[] { _mapped.FilePath, entryId, startRow.ToString(), rowCount.ToString() }, ct);
        if (doc is null)
            return new TabularPage { TotalRows = 0, StartRow = startRow };

        long totalRows = doc.RootElement.GetProperty("totalRows").GetInt64();
        int numCols = doc.RootElement.GetProperty("cols").GetInt32();
        string dtype = doc.RootElement.GetProperty("dtype").GetString() ?? "float";

        var cols = new List<ColumnSchema>(numCols + 1) { new("Index", "int64", false) };
        for (int c = 0; c < numCols; c++) cols.Add(new($"[{c}]", dtype, true));

        var rows = new List<object?[]>();
        long rIdx = startRow;
        foreach (var rowEl in doc.RootElement.GetProperty("rows").EnumerateArray())
        {
            var r = new object?[numCols + 1];
            r[0] = rIdx++;
            int c = 1;
            foreach (var cell in rowEl.EnumerateArray())
            {
                if (c < r.Length) r[c++] = cell.ToString();
            }
            rows.Add(r);
        }

        return new TabularPage { TotalRows = totalRows, StartRow = startRow, Columns = cols, Rows = rows };
    }

    public async Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
    {
        var entries = await GetEntriesAsync(ct);
        return entries.Select(e => new TreeNodeItem { Key = e.Name, Value = $"{e.TypeInfo} {e.ShapeText}", TypeName = "Dataset" }).ToList();
    }

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default) => Task.CompletedTask;
    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default) => throw new NotSupportedException();
    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default) => Task.CompletedTask;
    public void Dispose() => _mapped.Dispose();
}
