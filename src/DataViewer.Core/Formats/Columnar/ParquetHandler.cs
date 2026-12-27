using System.Diagnostics;
using DataViewer.Core.Models;
using DuckDB.NET.Data;

namespace DataViewer.Core.Formats.Columnar;

/// <summary>
/// Native C++ DuckDB-backed Parquet (.parquet) handler.
/// Supports all Parquet encodings/compressions/Thrift versions, out-of-core section-wise paging,
/// full SQL queries over Parquet, inline cell editing, and atomic COPY TO PARQUET saving.
/// </summary>
public sealed class ParquetHandler : IDataFileSession
{
    private readonly string _path;
    private readonly string _escapedPath;
    private readonly DuckDBConnection _conn;
    private readonly List<ColumnSchema> _columns = new();
    private readonly Dictionary<(long Row, int Col), object?> _edits = new();
    private readonly long _totalRows;
    private readonly long _fileSizeBytes;

    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => _edits.Count > 0;

    public ParquetHandler(string path)
    {
        var sw = Stopwatch.StartNew();
        _path = path;
        _escapedPath = path.Replace("'", "''");
        _fileSizeBytes = new FileInfo(path).Length;

        _conn = new DuckDBConnection("DataSource=:memory:");
        _conn.Open();

        // Count rows via Parquet metadata (O(1) in DuckDB)
        using (var cntCmd = _conn.CreateCommand())
        {
            cntCmd.CommandText = $"SELECT COUNT(*) FROM read_parquet('{_escapedPath}');";
            _totalRows = Convert.ToInt64(cntCmd.ExecuteScalar() ?? 0);
        }

        // Describe schema
        _columns.Add(new ColumnSchema("Row #", "int64", false));
        using (var descCmd = _conn.CreateCommand())
        {
            descCmd.CommandText = $"DESCRIBE SELECT * FROM read_parquet('{_escapedPath}');";
            using var r = descCmd.ExecuteReader();
            while (r.Read())
            {
                string colName = r.GetString(0);
                string colType = r.GetString(1);
                _columns.Add(new ColumnSchema(colName, colType, true));
            }
        }

        // Create a convenient view `data` for SQL queries
        using (var viewCmd = _conn.CreateCommand())
        {
            viewCmd.CommandText = $"CREATE OR REPLACE VIEW data AS SELECT * FROM read_parquet('{_escapedPath}');";
            viewCmd.ExecuteNonQuery();
        }

        sw.Stop();
        Summary = new FileSummary(
            Path: path,
            FormatName: "Apache Parquet (DuckDB Native)",
            Category: DataCategory.ColumnarAndDatabases,
            PreferredLayout: ViewLayoutKind.TabularGrid,
            FileSizeBytes: _fileSizeBytes,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: false,
            SummaryText: $"Rows: {_totalRows:N0} | Columns: {_columns.Count - 1} | Engine: DuckDB C++",
            SupportsSql: true
        );
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
    {
        var list = new List<DataEntryInfo>
        {
            new("data", Path.GetFileName(_path), "Parquet Table (View: data)", _totalRows, _fileSizeBytes, $"{_totalRows:N0} x {_columns.Count - 1}")
        };
        return Task.FromResult<IReadOnlyList<DataEntryInfo>>(list);
    }

    public Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        var rows = new List<object?[]>(rowCount);
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"SELECT * FROM read_parquet('{_escapedPath}') LIMIT {rowCount} OFFSET {startRow};";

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
                    arr[c + 1] = r.IsDBNull(c) ? null : FormatDuckValue(r.GetValue(c));
            }
            rows.Add(arr);
            rowIdx++;
        }

        return Task.FromResult(new TabularPage
        {
            TotalRows = _totalRows,
            StartRow = startRow,
            Columns = _columns,
            Rows = rows
        });
    }

    private static object? FormatDuckValue(object? val)
    {
        if (val is byte[] bytes) return $"<{bytes.Length} bytes>";
        return val;
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
    {
        var nodes = _columns.Skip(1)
            .Select(c => new TreeNodeItem { Key = c.Name, Value = c.DataType, TypeName = "Parquet Column" })
            .ToList();
        return Task.FromResult<IReadOnlyList<TreeNodeItem>>(nodes);
    }

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default)
    {
        if (edit.Column <= 0) return Task.CompletedTask;
        _edits[(edit.Row, edit.Column)] = edit.NewValue;
        return Task.CompletedTask;
    }

    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = query;
        using var r = cmd.ExecuteReader();
        var cols = new List<ColumnSchema>(r.FieldCount);
        for (int i = 0; i < r.FieldCount; i++)
            cols.Add(new ColumnSchema(r.GetName(i), r.GetDataTypeName(i), false));

        var rows = new List<object?[]>();
        while (r.Read() && rows.Count < 10_000)
        {
            ct.ThrowIfCancellationRequested();
            var arr = new object?[r.FieldCount];
            for (int i = 0; i < r.FieldCount; i++)
                arr[i] = r.IsDBNull(i) ? null : FormatDuckValue(r.GetValue(i));
            rows.Add(arr);
        }

        return Task.FromResult(new TabularPage
        {
            TotalRows = rows.Count,
            StartRow = 0,
            Columns = cols,
            Rows = rows,
            PageNote = rows.Count == 10_000 ? "Query output capped at 10,000 rows for UI responsiveness." : "Tip: Query the Parquet file using table name `data` (e.g. SELECT * FROM data LIMIT 50)."
        });
    }

    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default)
        => throw new NotSupportedException();

    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default)
    {
        string dest = targetPath ?? _path;
        string tmp = dest + ".tmp";
        string escapedTmp = tmp.Replace("'", "''");

        if (_edits.Count == 0)
        {
            if (!string.Equals(Path.GetFullPath(dest), Path.GetFullPath(_path), StringComparison.OrdinalIgnoreCase))
                File.Copy(_path, dest, overwrite: true);
            return Task.CompletedTask;
        }

        // Materialize into temp DuckDB table with row_number, apply edits, and COPY TO PARQUET
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = $"CREATE OR REPLACE TEMP TABLE _edit_buf AS SELECT row_number() OVER () - 1 AS _rn, * FROM read_parquet('{_escapedPath}');";
            cmd.ExecuteNonQuery();
        }

        foreach (var ((rowIdx, colIdx), newVal) in _edits)
        {
            ct.ThrowIfCancellationRequested();
            if (colIdx <= 0 || colIdx >= _columns.Count) continue;
            string colName = _columns[colIdx].Name.Replace("\"", "\"\"");
            using var upd = _conn.CreateCommand();
            upd.CommandText = $"UPDATE _edit_buf SET \"{colName}\" = $val WHERE _rn = $rn;";
            upd.Parameters.Add(new DuckDBParameter("val", newVal ?? DBNull.Value));
            upd.Parameters.Add(new DuckDBParameter("rn", rowIdx));
            upd.ExecuteNonQuery();
        }

        using (var copyCmd = _conn.CreateCommand())
        {
            copyCmd.CommandText = $"COPY (SELECT * EXCLUDE (_rn) FROM _edit_buf) TO '{escapedTmp}' (FORMAT PARQUET);";
            copyCmd.ExecuteNonQuery();
        }

        File.Move(tmp, dest, overwrite: true);
        _edits.Clear();
        return Task.CompletedTask;
    }

    public void Dispose() => _conn.Dispose();
}
