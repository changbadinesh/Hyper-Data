using System.Diagnostics;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using DataViewer.Core.Models;

namespace DataViewer.Core.Formats.Columnar;

/// <summary>
/// Native Apache Arrow / Feather (.arrow / .feather) IPC File reader.
/// Streams RecordBatches section-wise without loading the whole file into RAM.
/// </summary>
public sealed class ArrowFeatherHandler : IDataFileSession
{
    private readonly string _path;
    private readonly FileStream _fs;
    private readonly ArrowFileReader _reader;
    private readonly List<ColumnSchema> _columns = new();
    private readonly List<long> _batchRowCounts = new();
    private readonly long _totalRows;

    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => false;

    public ArrowFeatherHandler(string path)
    {
        var sw = Stopwatch.StartNew();
        _path = path;
        _fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        _reader = new ArrowFileReader(_fs);

        int batchCount = _reader.RecordBatchCountAsync().GetAwaiter().GetResult();
        Schema? schema = null;
        for (int i = 0; i < batchCount; i++)
        {
            using var batch = _reader.ReadRecordBatchAsync(i).GetAwaiter().GetResult();
            schema ??= batch.Schema;
            _batchRowCounts.Add(batch.Length);
            _totalRows += batch.Length;
        }

        _columns.Add(new ColumnSchema("Row #", "int64", false));
        if (schema is not null)
        {
            foreach (var f in schema.FieldsList)
                _columns.Add(new ColumnSchema(f.Name, f.DataType.Name, false));
        }

        sw.Stop();
        Summary = new FileSummary(
            Path: path,
            FormatName: "Apache Arrow / Feather",
            Category: DataCategory.ColumnarAndDatabases,
            PreferredLayout: ViewLayoutKind.TabularGrid,
            FileSizeBytes: _fs.Length,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: true,
            SummaryText: $"RecordBatches: {batchCount} | Rows: {_totalRows:N0} | Columns: {_columns.Count - 1}"
        );
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DataEntryInfo>>(new[]
        {
            new DataEntryInfo("arrow", Path.GetFileName(_path), "Arrow IPC", _totalRows, _fs.Length)
        });

    public async Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        var rows = new List<object?[]>();
        long cursor = 0;
        long endRow = startRow + rowCount;

        for (int b = 0; b < _batchRowCounts.Count; b++)
        {
            ct.ThrowIfCancellationRequested();
            long bRows = _batchRowCounts[b];
            long bEnd = cursor + bRows;
            if (bEnd <= startRow) { cursor = bEnd; continue; }
            if (cursor >= endRow) break;

            using var batch = await _reader.ReadRecordBatchAsync(b, ct);
            int localStart = (int)Math.Max(0, startRow - cursor);
            int localTake = (int)Math.Min(bRows - localStart, endRow - (cursor + localStart));

            for (int r = 0; r < localTake; r++)
            {
                var rowArr = new object?[_columns.Count];
                rowArr[0] = cursor + localStart + r;
                for (int c = 0; c < batch.ColumnCount; c++)
                    rowArr[c + 1] = GetArrowValue(batch.Column(c), localStart + r);
                rows.Add(rowArr);
            }
            cursor = bEnd;
        }

        return new TabularPage { TotalRows = _totalRows, StartRow = startRow, Columns = _columns, Rows = rows };
    }

    private static object? GetArrowValue(IArrowArray arr, int idx)
    {
        if (arr.IsNull(idx)) return null;
        return arr switch
        {
            Int64Array a => a.GetValue(idx),
            Int32Array a => a.GetValue(idx),
            Int16Array a => a.GetValue(idx),
            Int8Array a => a.GetValue(idx),
            UInt64Array a => a.GetValue(idx),
            UInt32Array a => a.GetValue(idx),
            FloatArray a => a.GetValue(idx),
            DoubleArray a => a.GetValue(idx),
            BooleanArray a => a.GetValue(idx),
            StringArray a => a.GetString(idx),
            _ => arr.GetType().Name
        };
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<TreeNodeItem>>(_columns.Skip(1).Select(c => new TreeNodeItem { Key = c.Name, Value = c.DataType, TypeName = "Field" }).ToList());

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default) => Task.CompletedTask;
    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default) => throw new NotSupportedException();
    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default) => Task.CompletedTask;

    public void Dispose()
    {
        _reader.Dispose();
        _fs.Dispose();
    }
}
