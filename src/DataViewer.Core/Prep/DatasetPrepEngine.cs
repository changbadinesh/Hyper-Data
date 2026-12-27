using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DataViewer.Core.Models;
using DuckDB.NET.Data;

namespace DataViewer.Core.Prep;

public sealed record ColumnStats(
    string ColumnName,
    long Count,
    long NullOrEmptyCount,
    long UniqueCount,
    string? Min,
    string? Max,
    double? Mean,
    double? StdDev);

public enum FilterOperator
{
    Contains,
    Equals,
    NotEquals,
    GreaterThan,
    LessThan,
    Regex
}

/// <summary>
/// High-speed in-memory &amp; DuckDB-accelerated Dataset Preparation Engine:
/// Cleaning (drop nulls/NaNs, deduplicate, trim), Pruning (drop columns/rows),
/// Rearranging/Sorting/Shuffling, Filtering, Analytics, and Train/Val/Test Split Export.
/// </summary>
public static class DatasetPrepEngine
{
    public static TabularPage Filter(TabularPage page, int colIdx, FilterOperator op, string value)
    {
        if (colIdx < 0 || colIdx >= page.Columns.Count) return page;
        Regex? rx = op == FilterOperator.Regex ? new Regex(value, RegexOptions.IgnoreCase | RegexOptions.Compiled) : null;
        double.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out double targetNum);

        var filtered = new List<object?[]>();
        foreach (var row in page.Rows)
        {
            string cell = colIdx < row.Length ? (row[colIdx]?.ToString() ?? "") : "";
            bool match = op switch
            {
                FilterOperator.Contains => cell.Contains(value, StringComparison.OrdinalIgnoreCase),
                FilterOperator.Equals => string.Equals(cell, value, StringComparison.OrdinalIgnoreCase),
                FilterOperator.NotEquals => !string.Equals(cell, value, StringComparison.OrdinalIgnoreCase),
                FilterOperator.GreaterThan => double.TryParse(cell, NumberStyles.Any, CultureInfo.InvariantCulture, out double d) && d > targetNum,
                FilterOperator.LessThan => double.TryParse(cell, NumberStyles.Any, CultureInfo.InvariantCulture, out double d2) && d2 < targetNum,
                FilterOperator.Regex => rx!.IsMatch(cell),
                _ => true
            };
            if (match) filtered.Add(row);
        }

        return new TabularPage
        {
            TotalRows = filtered.Count,
            StartRow = 0,
            Columns = page.Columns,
            Rows = filtered,
            PageNote = $"Filtered: {filtered.Count:N0} of {page.Rows.Count:N0} rows"
        };
    }

    public static TabularPage Sort(TabularPage page, int colIdx, bool ascending)
    {
        if (colIdx < 0 || colIdx >= page.Columns.Count) return page;
        var sorted = page.Rows.ToList();
        sorted.Sort((a, b) =>
        {
            string sa = colIdx < a.Length ? (a[colIdx]?.ToString() ?? "") : "";
            string sb = colIdx < b.Length ? (b[colIdx]?.ToString() ?? "") : "";
            int cmp = double.TryParse(sa, NumberStyles.Any, CultureInfo.InvariantCulture, out double da) &&
                      double.TryParse(sb, NumberStyles.Any, CultureInfo.InvariantCulture, out double db)
                ? da.CompareTo(db)
                : string.Compare(sa, sb, StringComparison.OrdinalIgnoreCase);
            return ascending ? cmp : -cmp;
        });

        return new TabularPage
        {
            TotalRows = sorted.Count,
            StartRow = page.StartRow,
            Columns = page.Columns,
            Rows = sorted,
            PageNote = $"Sorted by {page.Columns[colIdx].Name} ({(ascending ? "ASC" : "DESC")})"
        };
    }

    public static TabularPage Shuffle(TabularPage page, int seed = 42)
    {
        var rng = new Random(seed);
        var list = page.Rows.ToList();
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
        return new TabularPage
        {
            TotalRows = list.Count,
            StartRow = page.StartRow,
            Columns = page.Columns,
            Rows = list,
            PageNote = $"Shuffled (seed={seed})"
        };
    }

    public static TabularPage DropNullOrNaNRows(TabularPage page)
    {
        var cleaned = page.Rows.Where(row => row.All(cell =>
        {
            if (cell is null) return false;
            string s = cell.ToString()?.Trim() ?? "";
            return !string.IsNullOrEmpty(s) &&
                   !s.Equals("NaN", StringComparison.OrdinalIgnoreCase) &&
                   !s.Equals("null", StringComparison.OrdinalIgnoreCase) &&
                   !s.Equals("<null>", StringComparison.OrdinalIgnoreCase);
        })).ToList();

        return new TabularPage
        {
            TotalRows = cleaned.Count,
            StartRow = 0,
            Columns = page.Columns,
            Rows = cleaned,
            PageNote = $"Cleaned nulls/NaNs: removed {page.Rows.Count - cleaned.Count:N0} rows"
        };
    }

    public static TabularPage Deduplicate(TabularPage page)
    {
        var seen = new HashSet<string>();
        var deduped = new List<object?[]>();
        foreach (var row in page.Rows)
        {
            string key = string.Join("\u001F", row.Skip(1).Select(c => c?.ToString() ?? ""));
            if (seen.Add(key)) deduped.Add(row);
        }
        return new TabularPage
        {
            TotalRows = deduped.Count,
            StartRow = 0,
            Columns = page.Columns,
            Rows = deduped,
            PageNote = $"Deduplicated: removed {page.Rows.Count - deduped.Count:N0} duplicate rows"
        };
    }

    public static TabularPage TrimWhitespace(TabularPage page)
    {
        var trimmed = page.Rows.Select(r =>
            r.Select(c => c is string s ? s.Trim() : (object?)(c?.ToString()?.Trim())).ToArray()
        ).ToList();
        return new TabularPage
        {
            TotalRows = trimmed.Count,
            StartRow = page.StartRow,
            Columns = page.Columns,
            Rows = trimmed,
            PageNote = "Trimmed leading/trailing whitespace across all cells"
        };
    }

    public static TabularPage PruneColumn(TabularPage page, int colIdx)
    {
        if (colIdx < 0 || colIdx >= page.Columns.Count || page.Columns.Count <= 1) return page;
        var newCols = page.Columns.Where((_, i) => i != colIdx).ToList();
        var newRows = page.Rows.Select(r => r.Where((_, i) => i != colIdx).ToArray()).ToList();
        return new TabularPage
        {
            TotalRows = newRows.Count,
            StartRow = page.StartRow,
            Columns = newCols,
            Rows = newRows,
            PageNote = $"Pruned column '{page.Columns[colIdx].Name}'"
        };
    }

    public static List<ColumnStats> ComputeColumnStats(TabularPage page)
    {
        var stats = new List<ColumnStats>(page.Columns.Count);
        for (int c = 0; c < page.Columns.Count; c++)
        {
            long nulls = 0;
            var uniq = new HashSet<string>();
            var nums = new List<double>();
            string? minStr = null, maxStr = null;

            foreach (var row in page.Rows)
            {
                string s = c < row.Length ? (row[c]?.ToString() ?? "") : "";
                if (string.IsNullOrWhiteSpace(s) || s.Equals("NaN", StringComparison.OrdinalIgnoreCase) || s == "<null>")
                {
                    nulls++;
                    continue;
                }
                uniq.Add(s);
                if (double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out double d) && !double.IsNaN(d))
                    nums.Add(d);
                if (minStr is null || string.Compare(s, minStr, StringComparison.Ordinal) < 0) minStr = s;
                if (maxStr is null || string.Compare(s, maxStr, StringComparison.Ordinal) > 0) maxStr = s;
            }

            double? mean = nums.Count > 0 ? nums.Average() : null;
            double? std = nums.Count > 1
                ? Math.Sqrt(nums.Sum(x => (x - mean!.Value) * (x - mean.Value)) / (nums.Count - 1))
                : null;

            stats.Add(new ColumnStats(
                page.Columns[c].Name,
                page.Rows.Count,
                nulls,
                uniq.Count,
                nums.Count > 0 ? nums.Min().ToString("G6") : minStr,
                nums.Count > 0 ? nums.Max().ToString("G6") : maxStr,
                mean,
                std));
        }
        return stats;
    }

    public static void ExportPage(TabularPage page, string destPath)
    {
        string ext = Path.GetExtension(destPath).ToLowerInvariant();
        if (ext == ".jsonl" || ext == ".ndjson")
        {
            using var sw = new StreamWriter(destPath, false, new UTF8Encoding(false));
            foreach (var row in page.Rows)
            {
                var dict = new Dictionary<string, object?>();
                for (int c = 0; c < Math.Min(page.Columns.Count, row.Length); c++)
                    dict[page.Columns[c].Name] = row[c];
                sw.WriteLine(JsonSerializer.Serialize(dict));
            }
            return;
        }

        if (ext == ".parquet")
        {
            string tmpCsv = destPath + ".tmp.csv";
            ExportCsv(page, tmpCsv, ',');
            try
            {
                using var conn = new DuckDBConnection("DataSource=:memory:");
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"COPY (SELECT * FROM read_csv_auto('{tmpCsv.Replace("'", "''")}')) TO '{destPath.Replace("'", "''")}' (FORMAT PARQUET);";
                cmd.ExecuteNonQuery();
            }
            finally { try { File.Delete(tmpCsv); } catch { } }
            return;
        }

        ExportCsv(page, destPath, ext == ".tsv" ? '\t' : ',');
    }

    public static void ExportTrainValTestSplits(TabularPage page, string outDir, string baseName, string ext, double trainRatio = 0.8, double valRatio = 0.1, int seed = 42)
    {
        Directory.CreateDirectory(outDir);
        var shuffled = Shuffle(page, seed);
        int total = shuffled.Rows.Count;
        int trainEnd = (int)(total * trainRatio);
        int valEnd = trainEnd + (int)(total * valRatio);

        ExportPage(new TabularPage { Columns = page.Columns, Rows = shuffled.Rows.Take(trainEnd).ToList(), TotalRows = trainEnd }, Path.Combine(outDir, $"{baseName}_train{ext}"));
        ExportPage(new TabularPage { Columns = page.Columns, Rows = shuffled.Rows.Skip(trainEnd).Take(valEnd - trainEnd).ToList(), TotalRows = valEnd - trainEnd }, Path.Combine(outDir, $"{baseName}_val{ext}"));
        ExportPage(new TabularPage { Columns = page.Columns, Rows = shuffled.Rows.Skip(valEnd).ToList(), TotalRows = total - valEnd }, Path.Combine(outDir, $"{baseName}_test{ext}"));
    }

    private static void ExportCsv(TabularPage page, string path, char delim)
    {
        using var sw = new StreamWriter(path, false, new UTF8Encoding(false));
        sw.WriteLine(string.Join(delim, page.Columns.Select(c => EscapeCsv(c.Name, delim))));
        foreach (var row in page.Rows)
            sw.WriteLine(string.Join(delim, Enumerable.Range(0, page.Columns.Count).Select(i => EscapeCsv(i < row.Length ? row[i]?.ToString() ?? "" : "", delim))));
    }

    private static string EscapeCsv(string s, char delim)
        => (s.Contains(delim) || s.Contains('"') || s.Contains('\n') || s.Contains('\r'))
            ? $"\"{s.Replace("\"", "\"\"")}\""
            : s;
}
