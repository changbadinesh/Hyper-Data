using System.Diagnostics;
using DataViewer.Core.Models;
using Microsoft.Data.Sqlite;

namespace DataViewer.Core.Formats.Columnar;

/// <summary>
/// Native SQLite (.sqlite / .db / Milvus Lite / Chroma sqlite) handler.
/// Uses LIMIT/OFFSET section-wise paging, supports arbitrary SQL queries, inline editing &amp; atomic save.
/// </summary>
public sealed class SqliteHandler : IDataFileSession
{
    private readonly string _path;
    private readonly SqliteConnection _conn;
    private readonly List<DataEntryInfo> _tables = new();
    private readonly Dictionary<(string Table, long Row, int Col), object?> _edits = new();
    private readonly Dictionary<string, List<ColumnSchema>> _schemas = new();

    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => _edits.Count > 0;

    public SqliteHandler(string path, string formatLabel = "SQLite Database (.sqlite/.db)")
    {
        var sw = Stopwatch.StartNew();
        _path = path;
        var csb = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite };
        _conn = new SqliteConnection(csb.ToString());
        _conn.Open();

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT name, type FROM sqlite_master WHERE type IN ('table','view') AND name NOT LIKE 'sqlite_%' ORDER BY name;";
        using var r = cmd.ExecuteReader();
        var names = new List<(string Name, string Type)>();
        while (r.Read())
            names.Add((r.GetString(0), r.GetString(1)));
        r.Close();

        foreach (var (name, type) in names)
        {
            long count = 0;
            try
            {
                using var cntCmd = _conn.CreateCommand();
                cntCmd.CommandText = $"SELECT COUNT(*) FROM \"{name.Replace("\"", "\"\"")}\";";
                count = Convert.ToInt64(cntCmd.ExecuteScalar() ?? 0);
            }
            catch { }
            _tables.Add(new DataEntryInfo(name, name, type.ToUpperInvariant(), count, 0));
        }

        sw.Stop();
        Summary = new FileSummary(
            Path: path,
            FormatName: formatLabel,
            Category: DataCategory.ColumnarAndDatabases,
            PreferredLayout: ViewLayoutKind.TabularGrid,
            FileSizeBytes: new FileInfo(path).Length,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: false,
            SummaryText: $"Tables/Views: {_tables.Count} | Total Rows: {_tables.Sum(t => t.ElementCount ?? 0):N0}",
            SupportsSql: true
        );
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DataEntryInfo>>(_tables);

    private List<ColumnSchema> GetTableSchema(string table)
    {
        if (_schemas.TryGetValue(table, out var cached)) return cached;
        var list = new List<ColumnSchema> { new("rowid", "INTEGER", false) };
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info(\"{table.Replace("\"", "\"\"")}\");";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new ColumnSchema(r.GetString(1), r.GetString(2), true));
        _schemas[table] = list;
        return list;
    }

    public Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        string table = string.IsNullOrEmpty(entryId) && _tables.Count > 0 ? _tables[0].Id : entryId;
        if (string.IsNullOrEmpty(table))
            return Task.FromResult(new TabularPage());

        var cols = GetTableSchema(table);
        long total = _tables.FirstOrDefault(t => t.Id == table)?.ElementCount ?? 0;

        using var cmd = _conn.CreateCommand();
        string safeTable = table.Replace("\"", "\"\"");
        cmd.CommandText = $"SELECT rowid, * FROM \"{safeTable}\" LIMIT @limit OFFSET @offset;";
        cmd.Parameters.AddWithValue("@limit", rowCount);
        cmd.Parameters.AddWithValue("@offset", startRow);

        var rows = new List<object?[]>();
        using var r = cmd.ExecuteReader();
        long rowCursor = startRow;
        while (r.Read())
        {
            ct.ThrowIfCancellationRequested();
            var arr = new object?[cols.Count];
            for (int c = 0; c < Math.Min(r.FieldCount, cols.Count); c++)
            {
                if (c > 0 && _edits.TryGetValue((table, rowCursor, c), out var ed))
                    arr[c] = ed;
                else
                    arr[c] = r.IsDBNull(c) ? null : r.GetValue(c);
            }
            rows.Add(arr);
            rowCursor++;
        }

        return Task.FromResult(new TabularPage
        {
            TotalRows = total,
            StartRow = startRow,
            Columns = cols,
            Rows = rows
        });
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
    {
        var nodes = new List<TreeNodeItem>();
        foreach (var t in _tables)
        {
            var n = new TreeNodeItem { Key = t.Name, Value = $"{t.ElementCount:N0} rows", TypeName = t.TypeInfo };
            foreach (var col in GetTableSchema(t.Id))
                n.Children.Add(new TreeNodeItem { Key = col.Name, Value = col.DataType, TypeName = "Column" });
            nodes.Add(n);
        }
        return Task.FromResult<IReadOnlyList<TreeNodeItem>>(nodes);
    }

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default)
    {
        if (edit.Column <= 0) return Task.CompletedTask;
        _edits[(edit.EntryId, edit.Row, edit.Column)] = edit.NewValue;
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
                arr[i] = r.IsDBNull(i) ? null : r.GetValue(i);
            rows.Add(arr);
        }

        return Task.FromResult(new TabularPage
        {
            TotalRows = rows.Count,
            StartRow = 0,
            Columns = cols,
            Rows = rows,
            PageNote = rows.Count == 10_000 ? "Query output capped at 10,000 rows for UI responsiveness." : null
        });
    }

    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default)
        => throw new NotSupportedException();

    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default)
    {
        using var tx = _conn.BeginTransaction();
        foreach (var ((table, rowIdx, colIdx), newVal) in _edits)
        {
            ct.ThrowIfCancellationRequested();
            var schema = GetTableSchema(table);
            if (colIdx <= 0 || colIdx >= schema.Count) continue;
            string colName = schema[colIdx].Name.Replace("\"", "\"\"");
            string safeTable = table.Replace("\"", "\"\"");

            // Find rowid at offset rowIdx
            using var idCmd = _conn.CreateCommand();
            idCmd.Transaction = tx;
            idCmd.CommandText = $"SELECT rowid FROM \"{safeTable}\" LIMIT 1 OFFSET @off;";
            idCmd.Parameters.AddWithValue("@off", rowIdx);
            object? rowIdObj = idCmd.ExecuteScalar();
            if (rowIdObj is null) continue;

            using var upd = _conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = $"UPDATE \"{safeTable}\" SET \"{colName}\" = @val WHERE rowid = @rid;";
            upd.Parameters.AddWithValue("@val", newVal ?? DBNull.Value);
            upd.Parameters.AddWithValue("@rid", rowIdObj);
            upd.ExecuteNonQuery();
        }
        tx.Commit();
        _edits.Clear();

        if (!string.IsNullOrEmpty(targetPath) && !string.Equals(Path.GetFullPath(targetPath), Path.GetFullPath(_path), StringComparison.OrdinalIgnoreCase))
        {
            using var dst = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = targetPath }.ToString());
            dst.Open();
            _conn.BackupDatabase(dst);
        }
        return Task.CompletedTask;
    }

    public void Dispose() => _conn.Dispose();
}
