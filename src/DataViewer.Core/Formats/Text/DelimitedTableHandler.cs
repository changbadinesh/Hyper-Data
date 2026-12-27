using System.Diagnostics;
using DataViewer.Core.Models;
using DuckDB.NET.Data;

namespace DataViewer.Core.Formats.Text;

/// <summary>
/// Out-of-core DuckDB-backed CSV / TSV handler.
/// Pages multi-GB delimited files section-wise, supports SQL queries, cell editing, and atomic save.
/// </summary>
public sealed class DelimitedTableHandler : IDataFileSession
{
    private readonly string _path;
    private readonly string _escapedPath;
    private readonly string _delim;
    private readonly DuckDBConnection _conn;
    private readonly List<ColumnSchema> _columns = new();
    private readonly Dictionary<(long Row, int Col), object?> _edits = new();
    private readonly long _totalRows;
    private readonly long _fileSize;

    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => _edits.Count > 0;

    public DelimitedTableHandler(string path, bool isTsv)
    {
        var sw = Stopwatch.StartNew();
        _path = path;
        _escapedPath = path.Replace("'", "''");
        _delim = isTsv ? "\\t" : ",";
        _fileSize = new FileInfo(path).Length;

        _conn = new DuckDBConnection("DataSource=:memory:");
        _conn.Open();

        string readExpr = $"read_csv_auto('{_escapedPath}', delim='{_delim}', header=true)";
        using (var cntCmd = _conn.CreateCommand())
        {
            cntCmd.CommandText = $"SELECT COUNT(*) FROM {readExpr};";
            _totalRows = Convert.ToInt64(cntCmd.ExecuteScalar() ?? 0);
        }

        _columns.Add(new ColumnSchema("Row #", "int64", false));
        using (var descCmd = _conn.CreateCommand())
        {
            descCmd.CommandText = $"DESCRIBE SELECT * FROM {readExpr};";
            using var r = descCmd.ExecuteReader();
            while (r.Read())
                _columns.Add(new ColumnSchema(r.GetString(0), r.GetString(1), true));
        }

        using (var viewCmd = _conn.CreateCommand())
        {
            viewCmd.CommandText = $"CREATE OR REPLACE VIEW data AS SELECT * FROM {readExpr};";
            viewCmd.ExecuteNonQuery();
        }

        sw.Stop();
        Summary = new FileSummary(
            Path: path,
            FormatName: isTsv ? "TSV Table (DuckDB)" : "CSV Table (DuckDB)",
            Category: DataCategory.ColumnarAndDatabases,
            PreferredLayout: ViewLayoutKind.TabularGrid,
            FileSizeBytes: _fileSize,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: false,
            SummaryText: $"Rows: {_totalRows:N0} | Columns: {_columns.Count - 1} | Engine: DuckDB C++",
            SupportsSql: true
        );
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DataEntryInfo>>(new[]
        {
            new DataEntryInfo("data", Path.GetFileName(_path), "Delimited Table (View: data)", _totalRows, _fileSize, $"{_totalRows:N0} x {_columns.Count - 1}")
        });

    public Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        var rows = new List<object?[]>(rowCount);
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"SELECT * FROM data LIMIT {rowCount} OFFSET {startRow};";
        using var r = cmd.ExecuteReader();
        long rowIdx = startRow;
        while (r.Read())
        {
            ct.ThrowIfCancellationRequested();
            var arr = new object?[_columns.Count];
            arr[0] = rowIdx;
            for (int c = 0; c < r.FieldCount && c + 1 < arr.Length; c++)
            {
                if (_edits.TryGetValue((rowIdx, c + 1), out var ed))
                    arr[c + 1] = ed;
                else
                    arr[c + 1] = r.IsDBNull(c) ? null : r.GetValue(c);
            }
            rows.Add(arr);
            rowIdx++;
        }
        return Task.FromResult(new TabularPage { TotalRows = _totalRows, StartRow = startRow, Columns = _columns, Rows = rows });
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<TreeNodeItem>>(_columns.Skip(1).Select(c => new TreeNodeItem { Key = c.Name, Value = c.DataType, TypeName = "Column" }).ToList());

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default)
    {
        if (edit.Column > 0) _edits[(edit.Row, edit.Column)] = edit.NewValue;
        return Task.CompletedTask;
    }

    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = query;
        using var r = cmd.ExecuteReader();
        var cols = Enumerable.Range(0, r.FieldCount).Select(i => new ColumnSchema(r.GetName(i), r.GetDataTypeName(i), false)).ToList();
        var rows = new List<object?[]>();
        while (r.Read() && rows.Count < 10_000)
        {
            var arr = new object?[r.FieldCount];
            for (int i = 0; i < r.FieldCount; i++) arr[i] = r.IsDBNull(i) ? null : r.GetValue(i);
            rows.Add(arr);
        }
        return Task.FromResult(new TabularPage { TotalRows = rows.Count, StartRow = 0, Columns = cols, Rows = rows });
    }

    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default)
        => throw new NotSupportedException();

    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default)
    {
        string dest = targetPath ?? _path;
        string tmp = dest + ".tmp";
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "CREATE OR REPLACE TEMP TABLE _edit_buf AS SELECT row_number() OVER () - 1 AS _rn, * FROM data;";
            cmd.ExecuteNonQuery();
        }
        foreach (var ((rowIdx, colIdx), newVal) in _edits)
        {
            if (colIdx <= 0 || colIdx >= _columns.Count) continue;
            string colName = _columns[colIdx].Name.Replace("\"", "\"\"");
            using var upd = _conn.CreateCommand();
            upd.CommandText = $"UPDATE _edit_buf SET \"{colName}\" = $val WHERE _rn = $rn;";
            upd.Parameters.Add(new DuckDBParameter("val", newVal ?? DBNull.Value));
            upd.Parameters.Add(new DuckDBParameter("rn", rowIdx));
            upd.ExecuteNonQuery();
        }
        using (var copy = _conn.CreateCommand())
        {
            copy.CommandText = $"COPY (SELECT * EXCLUDE (_rn) FROM _edit_buf) TO '{tmp.Replace("'", "''")}' (HEADER, DELIMITER '{_delim}');";
            copy.ExecuteNonQuery();
        }
        File.Move(tmp, dest, overwrite: true);
        _edits.Clear();
        return Task.CompletedTask;
    }

    public void Dispose() => _conn.Dispose();
}
