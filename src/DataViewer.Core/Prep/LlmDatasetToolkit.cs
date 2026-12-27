using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DataViewer.Core.Formats.Arrays;
using DataViewer.Core.Models;
using DuckDB.NET.Data;

namespace DataViewer.Core.Prep;

public sealed record BpeResult(
    int VocabSize,
    int MergeCount,
    int TotalTokensEncoded,
    List<(string Pair, int Freq)> TopMerges,
    int[] SampleTokenIds,
    string TokenizerJson);

/// <summary>
/// LLM &amp; ML Dataset Engineering Toolkit:
/// - Byte-Pair Encoding (BPE) Tokenizer trainer &amp; encoder
/// - TF-IDF Vectorizer
/// - Dense Word/Token Vector Embeddings (.vec)
/// - K-Fold Cross-Validation Splitting
/// - Batch File Merging
/// - PII Redaction
/// </summary>
public static partial class LlmDatasetToolkit
{
    [GeneratedRegex(@"[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}", RegexOptions.Compiled)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"https?://\S+", RegexOptions.Compiled)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"\b(?:\+?\d{1,3}[-.\s]?)?\(?\d{3}\)?[-.\s]?\d{3}[-.\s]?\d{4}\b", RegexOptions.Compiled)]
    private static partial Regex PhoneRegex();

    public static List<string> ExtractCorpusStrings(TabularPage? page, int colIdx, string[]? extraFiles = null)
    {
        var docs = new List<string>();
        if (page is not null && colIdx >= 0 && colIdx < page.Columns.Count)
        {
            foreach (var r in page.Rows)
            {
                string s = r[colIdx]?.ToString() ?? "";
                if (!string.IsNullOrWhiteSpace(s)) docs.Add(s);
            }
        }
        if (extraFiles is not null)
        {
            foreach (string f in extraFiles)
            {
                if (File.Exists(f))
                {
                    foreach (string line in File.ReadLines(f).Take(20_000))
                        if (!string.IsNullOrWhiteSpace(line)) docs.Add(line);
                }
            }
        }
        return docs;
    }

    public static BpeResult TrainAndEncodeBpe(IEnumerable<string> corpus, int numMerges = 100)
    {
        var wordFreqs = new Dictionary<List<string>, int>(new ListSeqComparer());
        var allWords = new List<string>();

        foreach (string doc in corpus)
        {
            foreach (string w in doc.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                allWords.Add(w);
                var syms = w.Select(c => c.ToString()).Append("</w>").ToList();
                wordFreqs[syms] = wordFreqs.TryGetValue(syms, out int c) ? c + 1 : 1;
            }
        }

        var vocab = new Dictionary<string, int>();
        foreach (var syms in wordFreqs.Keys)
            foreach (var s in syms)
                vocab.TryAdd(s, vocab.Count);

        var merges = new List<(string A, string B, int Freq)>();
        for (int step = 0; step < numMerges; step++)
        {
            var pairCounts = new Dictionary<(string, string), int>();
            foreach (var (syms, freq) in wordFreqs)
            {
                for (int i = 0; i + 1 < syms.Count; i++)
                {
                    var p = (syms[i], syms[i + 1]);
                    pairCounts[p] = pairCounts.TryGetValue(p, out int c) ? c + freq : freq;
                }
            }
            if (pairCounts.Count == 0) break;

            var best = pairCounts.MaxBy(kv => kv.Value);
            if (best.Value < 2) break;

            string mergedToken = best.Key.Item1 + best.Key.Item2;
            vocab.TryAdd(mergedToken, vocab.Count);
            merges.Add((best.Key.Item1, best.Key.Item2, best.Value));

            var updated = new Dictionary<List<string>, int>(new ListSeqComparer());
            foreach (var (syms, freq) in wordFreqs)
            {
                var ns = new List<string>(syms.Count);
                for (int i = 0; i < syms.Count; i++)
                {
                    if (i + 1 < syms.Count && syms[i] == best.Key.Item1 && syms[i + 1] == best.Key.Item2)
                    {
                        ns.Add(mergedToken);
                        i++;
                    }
                    else
                    {
                        ns.Add(syms[i]);
                    }
                }
                updated[ns] = updated.TryGetValue(ns, out int c) ? c + freq : freq;
            }
            wordFreqs = updated;
        }

        // Encode sample words
        var encodedIds = new List<int>();
        foreach (string w in allWords.Take(500))
        {
            var syms = w.Select(c => c.ToString()).Append("</w>").ToList();
            foreach (var (a, b, _) in merges)
            {
                string m = a + b;
                for (int i = 0; i + 1 < syms.Count; i++)
                {
                    if (syms[i] == a && syms[i + 1] == b)
                    {
                        syms[i] = m;
                        syms.RemoveAt(i + 1);
                    }
                }
            }
            foreach (string s in syms)
                encodedIds.Add(vocab.TryGetValue(s, out int id) ? id : 0);
        }

        string tokJson = JsonSerializer.Serialize(new
        {
            version = "1.0",
            model = new
            {
                type = "BPE",
                vocab,
                merges = merges.Select(m => $"{m.A} {m.B}").ToList()
            }
        }, new JsonSerializerOptions { WriteIndented = true });

        return new BpeResult(
            vocab.Count,
            merges.Count,
            encodedIds.Count,
            merges.Take(20).Select(m => ($"{m.A} + {m.B}", m.Freq)).ToList(),
            encodedIds.ToArray(),
            tokJson);
    }

    public static void SaveTokensAsNpy(int[] tokenIds, string npyPath)
    {
        var hdr = new NpyHeader(1, 0, "<i4", false, new long[] { tokenIds.Length }, 0, 4);
        using var fs = File.Create(npyPath);
        fs.Write(NpyCodec.BuildHeaderBytes(hdr));
        foreach (int id in tokenIds)
            fs.Write(BitConverter.GetBytes(id));
    }

    public static TabularPage ComputeTfIdf(IReadOnlyList<string> docs, int maxTerms = 100)
    {
        int nDocs = docs.Count;
        var df = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var docTokens = new List<Dictionary<string, int>>(nDocs);

        foreach (string doc in docs)
        {
            var tf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (string tok in Regex.Split(doc.ToLowerInvariant(), @"[^a-z0-9_]+"))
            {
                if (tok.Length < 2) continue;
                tf[tok] = tf.TryGetValue(tok, out int c) ? c + 1 : 1;
            }
            foreach (string term in tf.Keys)
                df[term] = df.TryGetValue(term, out int c) ? c + 1 : 1;
            docTokens.Add(tf);
        }

        var topTerms = df.OrderByDescending(kv => kv.Value).Take(maxTerms).Select(kv => kv.Key).ToList();
        var cols = new List<ColumnSchema> { new("Doc #", "int64", false) };
        foreach (string t in topTerms) cols.Add(new ColumnSchema(t, "float32", false));

        var rows = new List<object?[]>(Math.Min(nDocs, 500));
        for (int d = 0; d < Math.Min(nDocs, 500); d++)
        {
            var row = new object?[cols.Count];
            row[0] = (long)d;
            int totalTerms = Math.Max(1, docTokens[d].Values.Sum());
            for (int c = 0; c < topTerms.Count; c++)
            {
                string term = topTerms[c];
                double tfVal = docTokens[d].TryGetValue(term, out int cnt) ? (double)cnt / totalTerms : 0.0;
                double idfVal = Math.Log((double)(nDocs + 1) / (df[term] + 1)) + 1.0;
                row[c + 1] = (float)Math.Round(tfVal * idfVal, 4);
            }
            rows.Add(row);
        }

        return new TabularPage
        {
            TotalRows = rows.Count,
            StartRow = 0,
            Columns = cols,
            Rows = rows,
            PageNote = $"TF-IDF Matrix: {rows.Count} docs x {topTerms.Count} terms"
        };
    }

    public static void GenerateWordEmbeddingsVec(IEnumerable<string> corpus, string outVecPath, int dim = 32, int maxVocab = 200)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var tokenLists = new List<string[]>();
        foreach (string doc in corpus)
        {
            var toks = Regex.Split(doc.ToLowerInvariant(), @"[^a-z0-9_]+").Where(t => t.Length >= 2).ToArray();
            if (toks.Length == 0) continue;
            tokenLists.Add(toks);
            foreach (string t in toks) counts[t] = counts.TryGetValue(t, out int c) ? c + 1 : 1;
        }

        var vocab = counts.OrderByDescending(kv => kv.Value).Take(maxVocab).Select(kv => kv.Key).ToList();
        var vocabSet = vocab.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var vecs = vocab.ToDictionary(w => w, _ => new float[dim], StringComparer.OrdinalIgnoreCase);

        // Random-projection co-occurrence embeddings (window=3)
        var rng = new Random(42);
        var basis = vocab.ToDictionary(w => w, _ => Enumerable.Range(0, dim).Select(_ => (float)(rng.NextDouble() * 2 - 1)).ToArray(), StringComparer.OrdinalIgnoreCase);

        foreach (var toks in tokenLists)
        {
            for (int i = 0; i < toks.Length; i++)
            {
                if (!vocabSet.Contains(toks[i])) continue;
                var target = vecs[toks[i]];
                for (int j = Math.Max(0, i - 3); j <= Math.Min(toks.Length - 1, i + 3); j++)
                {
                    if (i == j || !vocabSet.Contains(toks[j])) continue;
                    var ctx = basis[toks[j]];
                    for (int d = 0; d < dim; d++) target[d] += ctx[d];
                }
            }
        }

        using var sw = new StreamWriter(outVecPath, false, new UTF8Encoding(false));
        sw.WriteLine($"{vocab.Count} {dim}");
        foreach (string w in vocab)
        {
            var v = vecs[w];
            float norm = MathF.Sqrt(v.Sum(x => x * x));
            if (norm > 1e-6f) for (int d = 0; d < dim; d++) v[d] /= norm;
            sw.WriteLine($"{w} {string.Join(" ", v.Select(x => x.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)))}");
        }
    }

    public static void ExportKFoldSplits(TabularPage page, string outDir, string baseName, int kFolds = 5, string ext = ".csv", int seed = 42)
    {
        Directory.CreateDirectory(outDir);
        var shuffled = DatasetPrepEngine.Shuffle(page, seed);
        int total = shuffled.Rows.Count;
        int foldSize = Math.Max(1, total / kFolds);

        for (int k = 0; k < kFolds; k++)
        {
            int valStart = k * foldSize;
            int valEnd = k == kFolds - 1 ? total : Math.Min(total, valStart + foldSize);
            var valRows = shuffled.Rows.Skip(valStart).Take(valEnd - valStart).ToList();
            var trainRows = shuffled.Rows.Take(valStart).Concat(shuffled.Rows.Skip(valEnd)).ToList();

            DatasetPrepEngine.ExportPage(new TabularPage { Columns = page.Columns, Rows = trainRows, TotalRows = trainRows.Count }, Path.Combine(outDir, $"{baseName}_fold{k}_train{ext}"));
            DatasetPrepEngine.ExportPage(new TabularPage { Columns = page.Columns, Rows = valRows, TotalRows = valRows.Count }, Path.Combine(outDir, $"{baseName}_fold{k}_val{ext}"));
        }
    }

    public static void MergeFiles(IReadOnlyList<string> inputPaths, string destPath)
    {
        string destExt = Path.GetExtension(destPath).ToLowerInvariant();
        if (destExt == ".parquet")
        {
            string firstExt = Path.GetExtension(inputPaths[0]).ToLowerInvariant();
            string quoted = string.Join(", ", inputPaths.Select(p => $"'{p.Replace("'", "''")}'"));
            using var conn = new DuckDBConnection("DataSource=:memory:");
            conn.Open();
            using var cmd = conn.CreateCommand();
            string reader = firstExt == ".parquet" ? $"read_parquet([{quoted}])" : $"read_csv_auto([{quoted}])";
            cmd.CommandText = $"COPY (SELECT * FROM {reader}) TO '{destPath.Replace("'", "''")}' (FORMAT PARQUET);";
            cmd.ExecuteNonQuery();
            return;
        }

        using var sw = new StreamWriter(destPath, false, new UTF8Encoding(false));
        bool wroteHeader = false;
        foreach (string p in inputPaths)
        {
            bool isCsv = Path.GetExtension(p).ToLowerInvariant() is ".csv" or ".tsv";
            int lineNo = 0;
            foreach (string line in File.ReadLines(p))
            {
                if (isCsv && lineNo == 0)
                {
                    if (!wroteHeader) { sw.WriteLine(line); wroteHeader = true; }
                }
                else
                {
                    sw.WriteLine(line);
                }
                lineNo++;
            }
        }
    }

    public static TabularPage RedactPii(TabularPage page)
    {
        var newRows = page.Rows.Select(row =>
            row.Select(cell =>
            {
                if (cell is null) return null;
                string s = cell.ToString() ?? "";
                s = EmailRegex().Replace(s, "[EMAIL]");
                s = UrlRegex().Replace(s, "[URL]");
                s = PhoneRegex().Replace(s, "[PHONE]");
                return (object?)s;
            }).ToArray()
        ).ToList();

        return new TabularPage
        {
            TotalRows = newRows.Count,
            StartRow = page.StartRow,
            Columns = page.Columns,
            Rows = newRows,
            PageNote = "Redacted Emails, URLs, and Phone Numbers across dataset"
        };
    }

    private sealed class ListSeqComparer : IEqualityComparer<List<string>>
    {
        public bool Equals(List<string>? x, List<string>? y) => x is not null && y is not null && x.SequenceEqual(y);
        public int GetHashCode(List<string> obj) => obj.Aggregate(17, (h, s) => h * 31 + s.GetHashCode());
    }
}
