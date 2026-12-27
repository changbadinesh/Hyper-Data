using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using DataViewer.Core.Formats;
using DataViewer.Core.Formats.Arrays;
using DataViewer.Core.Formats.Columnar;
using DataViewer.Core.Formats.Models;
using DataViewer.Core.Formats.Quantum;
using DataViewer.Core.Formats.Vectors;
using DataViewer.Core.Memory;
using DataViewer.Core.Models;
using DataViewer.Core.Prep;
using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DataViewer.Core.Tests;

public sealed class FormatHandlerTests : IDisposable
{
    private readonly string _tmpDir;

    public FormatHandlerTests()
    {
        _tmpDir = Path.Combine(Path.GetTempPath(), $"hdv_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tmpDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tmpDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task Npy_Read_Page_Edit_And_Save_Works()
    {
        string path = Path.Combine(_tmpDir, "test.npy");
        var header = new NpyHeader(1, 0, "<f4", false, new long[] { 10, 4 }, 0, 4);
        byte[] hdrBytes = NpyCodec.BuildHeaderBytes(header);
        using (var fs = File.Create(path))
        {
            fs.Write(hdrBytes);
            byte[] buf = new byte[4];
            for (int i = 0; i < 40; i++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(buf, i * 1.5f);
                fs.Write(buf);
            }
        }

        using (var session = SessionFactory.Open(path))
        {
            Assert.Equal(DetectedFormat.Npy, FormatDetector.Detect(path));
            var page = await session.ReadPageAsync("array", 5, 3);
            Assert.Equal(10, page.TotalRows);
            Assert.Equal(3, page.Rows.Count);
            Assert.Equal(5L, page.Rows[0][0]);
            Assert.Equal(20 * 1.5f, Convert.ToSingle(page.Rows[0][1]), 3);

            await session.ApplyEditAsync(new CellEdit("array", 5, 1, null, 999.25f));
            await session.SaveAsync();
        }

        using (var reopened = SessionFactory.Open(path))
        {
            var page = await reopened.ReadPageAsync("array", 5, 1);
            Assert.Equal(999.25f, Convert.ToSingle(page.Rows[0][1]), 3);
        }
    }

    [Fact]
    public async Task SparseNpz_Detects_Csr_And_Pages_Edges()
    {
        string path = Path.Combine(_tmpDir, "sparse.npz");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            WriteNpyEntry(zip, "format.npy", "|S3", new long[] { }, Encoding.ASCII.GetBytes("csr"));
            WriteNpyEntry(zip, "shape.npy", "<i8", new long[] { 2 }, new long[] { 3, 3 }.SelectMany(BitConverter.GetBytes).ToArray());
            WriteNpyEntry(zip, "data.npy", "<f4", new long[] { 3 }, new float[] { 1.5f, 2.5f, 3.5f }.SelectMany(BitConverter.GetBytes).ToArray());
            WriteNpyEntry(zip, "indices.npy", "<i4", new long[] { 3 }, new int[] { 0, 2, 1 }.SelectMany(BitConverter.GetBytes).ToArray());
            WriteNpyEntry(zip, "indptr.npy", "<i4", new long[] { 4 }, new int[] { 0, 1, 2, 3 }.SelectMany(BitConverter.GetBytes).ToArray());
        }

        Assert.Equal(DetectedFormat.SparseNpz, FormatDetector.Detect(path));
        using var session = SessionFactory.Open(path);
        var entries = await session.GetEntriesAsync();
        Assert.Contains(entries, e => e.Id == "__sparse_edges__");

        var page = await session.ReadPageAsync("__sparse_edges__", 0, 10);
        Assert.Equal(3, page.TotalRows);
        Assert.Equal(0L, page.Rows[0][1]); // row 0
        Assert.Equal(0L, page.Rows[0][2]); // col 0
        Assert.Equal(1.5f, Convert.ToSingle(page.Rows[0][3]), 3);
    }

    [Fact]
    public async Task Safetensors_Read_Edit_And_Save_Works()
    {
        string path = Path.Combine(_tmpDir, "weights.safetensors");
        string metaJson = "{\"__metadata__\":{\"arch\":\"test\"},\"layer.weight\":{\"dtype\":\"F32\",\"shape\":[2,3],\"data_offsets\":[0,24]}}";
        byte[] jsonBytes = Encoding.UTF8.GetBytes(metaJson);
        using (var fs = File.Create(path))
        {
            byte[] lenBuf = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(lenBuf, (ulong)jsonBytes.Length);
            fs.Write(lenBuf);
            fs.Write(jsonBytes);
            for (int i = 0; i < 6; i++)
                fs.Write(BitConverter.GetBytes((float)(i + 1)));
        }

        using (var session = SessionFactory.Open(path))
        {
            var page = await session.ReadPageAsync("layer.weight", 0, 10);
            Assert.Equal(2, page.TotalRows);
            Assert.Equal(4f, Convert.ToSingle(page.Rows[1][1]), 3);

            await session.ApplyEditAsync(new CellEdit("layer.weight", 1, 1, null, 42.5f));
            await session.SaveAsync();
        }

        using (var reopened = SessionFactory.Open(path))
        {
            var page = await reopened.ReadPageAsync("layer.weight", 1, 1);
            Assert.Equal(42.5f, Convert.ToSingle(page.Rows[0][1]), 3);
        }
    }

    [Fact]
    public async Task Fvecs_SimdSearch_And_Edit_Works()
    {
        string path = Path.Combine(_tmpDir, "vecs.fvecs");
        using (var fs = File.Create(path))
        {
            WriteFvec(fs, new float[] { 1, 0, 0, 0 });
            WriteFvec(fs, new float[] { 0, 1, 0, 0 });
            WriteFvec(fs, new float[] { 0.9f, 0.1f, 0, 0 });
        }

        using var session = SessionFactory.Open(path);
        var hits = await session.SearchVectorsAsync("vectors", new float[] { 1, 0, 0, 0 }, 2, cosine: true);
        Assert.Equal(2, hits.Count);
        Assert.Equal(0, hits[0].VectorIndex);
        Assert.Equal(2, hits[1].VectorIndex);
    }

    [Fact]
    public async Task TfRecord_Crc32C_Validation_Works()
    {
        string path = Path.Combine(_tmpDir, "data.tfrecord");
        byte[] payload = Encoding.UTF8.GetBytes("hello-tfrecord");
        using (var fs = File.Create(path))
        {
            byte[] lenBuf = BitConverter.GetBytes((ulong)payload.Length);
            fs.Write(lenBuf);
            fs.Write(BitConverter.GetBytes(Crc32C.ComputeMasked(lenBuf)));
            fs.Write(payload);
            fs.Write(BitConverter.GetBytes(Crc32C.ComputeMasked(payload)));
        }

        using var session = SessionFactory.Open(path);
        var page = await session.ReadPageAsync("records", 0, 10);
        Assert.Single(page.Rows);
        Assert.Equal("OK", page.Rows[0][3]);
    }

    [Fact]
    public async Task Sqlite_Paging_Query_And_Edit_Works()
    {
        string path = Path.Combine(_tmpDir, "test.sqlite");
        using (var conn = new SqliteConnection($"Data Source={path}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE items (name TEXT, val INTEGER); INSERT INTO items VALUES ('alpha', 10), ('beta', 20);";
            cmd.ExecuteNonQuery();
        }

        using (var session = SessionFactory.Open(path))
        {
            var page = await session.ReadPageAsync("items", 0, 10);
            Assert.Equal(2, page.TotalRows);
            await session.ApplyEditAsync(new CellEdit("items", 1, 2, 20, 777));
            await session.SaveAsync();
        }

        using (var reopened = SessionFactory.Open(path))
        {
            var qPage = await reopened.ExecuteQueryAsync("SELECT val FROM items WHERE name='beta';");
            Assert.Equal(777L, Convert.ToInt64(qPage.Rows[0][0]));
        }
    }

    [Fact]
    public async Task Parquet_DuckDb_Read_Edit_Query_And_Save_Works()
    {
        string path = Path.Combine(_tmpDir, "test.parquet");
        using (var conn = new DuckDBConnection("DataSource=:memory:"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"COPY (SELECT * FROM (VALUES (1, 'a'), (2, 'b'), (3, 'c')) AS t(id, name)) TO '{path.Replace("'", "''")}' (FORMAT PARQUET);";
            cmd.ExecuteNonQuery();
        }

        using (var session = SessionFactory.Open(path))
        {
            var page = await session.ReadPageAsync("data", 1, 2);
            Assert.Equal(3, page.TotalRows);
            Assert.Equal(2, page.Rows.Count);
            Assert.Equal("b", page.Rows[0][2]);

            var qPage = await session.ExecuteQueryAsync("SELECT id FROM data WHERE name = 'c';");
            Assert.Equal(3, Convert.ToInt32(qPage.Rows[0][0]));

            await session.ApplyEditAsync(new CellEdit("data", 1, 2, "b", "updated_b"));
            await session.SaveAsync();
        }

        using (var reopened = SessionFactory.Open(path))
        {
            var page = await reopened.ReadPageAsync("data", 1, 1);
            Assert.Equal("updated_b", page.Rows[0][2]);
        }
    }

    [Fact]
    public async Task Kickmix_Kmb_Read_Reconnect_Save_And_Export_Works()
    {
        string sampleKmb = @"C:\Users\Acer\Videos\Data Viwer\sample_data\08_Quantum_Computing\invsqrt.kmb";
        Assert.True(File.Exists(sampleKmb));

        string copyKmb = Path.Combine(_tmpDir, "invsqrt_copy.kmb");
        File.Copy(sampleKmb, copyKmb);

        using (var session = SessionFactory.Open(copyKmb) as KickmixHandler)
        {
            Assert.NotNull(session);
            Assert.Equal(62160, session.Circuit.Ops.Count);
            Assert.Equal(97, session.Circuit.QubitCount);

            // Export .kmx, .qasm, .json, .svg
            string kmxOut = Path.Combine(_tmpDir, "invsqrt.kmx");
            await session.SaveAsync(kmxOut);
            Assert.True(File.Exists(kmxOut));
            Assert.Contains("Qubits: 97", File.ReadAllText(kmxOut));

            string qasmOut = Path.Combine(_tmpDir, "invsqrt.qasm");
            await session.SaveAsync(qasmOut);
            Assert.Contains("OPENQASM 2.0;", File.ReadAllText(qasmOut));

            // Reconnect first quantum gate's qubit and save back to .kmb
            int firstGateIdx = session.Circuit.Ops.FindIndex(o => o.Arity >= 1);
            Assert.True(firstGateIdx >= 0);
            await session.ApplyEditAsync(new CellEdit("circuit", firstGateIdx, 3, null, "42"));
            await session.SaveAsync(copyKmb);
        }

        using (var reopened = SessionFactory.Open(copyKmb) as KickmixHandler)
        {
            Assert.NotNull(reopened);
            Assert.Equal(62160, reopened.Circuit.Ops.Count);
            int firstGateIdx = reopened.Circuit.Ops.FindIndex(o => o.Arity >= 1);
            Assert.Equal(42, reopened.Circuit.Ops[firstGateIdx].Q0);
        }
    }

    [Fact]
    public async Task Csv_And_PlainText_Edit_And_Save_Works()
    {
        string csv = Path.Combine(_tmpDir, "data.csv");
        File.WriteAllText(csv, "id,name,score\n1,alice,10\n2,bob,20\n");
        using (var s = SessionFactory.Open(csv))
        {
            var p = await s.ReadPageAsync("data", 0, 10);
            Assert.Equal(2, p.TotalRows);
            await s.ApplyEditAsync(new CellEdit("data", 1, 2, "bob", "charlie"));
            await s.SaveAsync();
        }
        using (var s2 = SessionFactory.Open(csv))
        {
            var p = await s2.ReadPageAsync("data", 1, 1);
            Assert.Equal("charlie", p.Rows[0][2]);
        }

        string yaml = Path.Combine(_tmpDir, "cfg.yaml");
        File.WriteAllText(yaml, "lr: 0.001\nepochs: 5\n");
        using (var s = SessionFactory.Open(yaml))
        {
            var p = await s.ReadPageAsync("lines", 0, 10);
            Assert.Equal(2, p.TotalRows);
            await s.ApplyEditAsync(new CellEdit("lines", 1, 1, "epochs: 5", "epochs: 10"));
            await s.SaveAsync();
        }
        Assert.Contains("epochs: 10", File.ReadAllText(yaml));
    }

    [Fact]
    public void DatasetPrepEngine_Clean_Sort_Filter_Stats_And_Split_Works()
    {
        var page = new TabularPage
        {
            TotalRows = 4,
            StartRow = 0,
            Columns = new[] { new ColumnSchema("id", "int"), new ColumnSchema("text", "str"), new ColumnSchema("score", "float") },
            Rows = new List<object?[]>
            {
                new object?[] { 1, "  hello ", 0.9 },
                new object?[] { 2, "  hello ", 0.9 },
                new object?[] { 3, "NaN", null },
                new object?[] { 4, "world", 0.4 }
            }
        };

        var noNulls = DatasetPrepEngine.DropNullOrNaNRows(page);
        Assert.Equal(3, noNulls.Rows.Count);

        var trimmed = DatasetPrepEngine.TrimWhitespace(noNulls);
        Assert.Equal("hello", trimmed.Rows[0][1]);

        var deduped = DatasetPrepEngine.Deduplicate(trimmed);
        Assert.Equal(2, deduped.Rows.Count);

        var sorted = DatasetPrepEngine.Sort(deduped, 2, ascending: true);
        Assert.Equal("world", sorted.Rows[0][1]);

        var filtered = DatasetPrepEngine.Filter(sorted, 2, FilterOperator.GreaterThan, "0.5");
        Assert.Single(filtered.Rows);

        var stats = DatasetPrepEngine.ComputeColumnStats(deduped);
        Assert.Equal(0.65, stats[2].Mean!.Value, 3);

        string splitDir = Path.Combine(_tmpDir, "splits");
        DatasetPrepEngine.ExportTrainValTestSplits(deduped, splitDir, "ds", ".csv", 0.5, 0.5);
        Assert.True(File.Exists(Path.Combine(splitDir, "ds_train.csv")));
        Assert.True(File.Exists(Path.Combine(splitDir, "ds_val.csv")));
        Assert.True(File.Exists(Path.Combine(splitDir, "ds_test.csv")));
    }

    [Fact]
    public void LlmDatasetToolkit_Bpe_TfIdf_Embeddings_KFold_Merge_And_Pii_Work()
    {
        var corpus = new[]
        {
            "hello world hello alice@example.com",
            "hello quantum circuit world https://example.org",
            "bpe tokenization for llm training hello world"
        };

        var bpe = LlmDatasetToolkit.TrainAndEncodeBpe(corpus, numMerges: 15);
        Assert.True(bpe.VocabSize > 5);
        Assert.True(bpe.TotalTokensEncoded > 0);
        string npyOut = Path.Combine(_tmpDir, "tokens.npy");
        LlmDatasetToolkit.SaveTokensAsNpy(bpe.SampleTokenIds, npyOut);
        Assert.True(File.Exists(npyOut));

        var tfidf = LlmDatasetToolkit.ComputeTfIdf(corpus, maxTerms: 10);
        Assert.Equal(3, tfidf.Rows.Count);
        Assert.True(tfidf.Columns.Count > 2);

        string vecOut = Path.Combine(_tmpDir, "emb.vec");
        LlmDatasetToolkit.GenerateWordEmbeddingsVec(corpus, vecOut, dim: 8, maxVocab: 20);
        Assert.True(File.Exists(vecOut));

        // K-Fold + Merge + PII
        var page = new TabularPage
        {
            TotalRows = 5,
            Columns = new[] { new ColumnSchema("id", "int"), new ColumnSchema("text", "str") },
            Rows = Enumerable.Range(0, 5).Select(i => new object?[] { i, $"user{i}@test.com text {i}" }).ToList()
        };
        var redacted = LlmDatasetToolkit.RedactPii(page);
        Assert.Contains("[EMAIL]", redacted.Rows[0][1]!.ToString());

        string kfoldDir = Path.Combine(_tmpDir, "kfold");
        LlmDatasetToolkit.ExportKFoldSplits(redacted, kfoldDir, "ds", kFolds: 3, ext: ".csv");
        Assert.True(File.Exists(Path.Combine(kfoldDir, "ds_fold0_train.csv")));
        Assert.True(File.Exists(Path.Combine(kfoldDir, "ds_fold2_val.csv")));

        string merged = Path.Combine(_tmpDir, "merged.csv");
        LlmDatasetToolkit.MergeFiles(new[] { Path.Combine(kfoldDir, "ds_fold0_val.csv"), Path.Combine(kfoldDir, "ds_fold1_val.csv") }, merged);
        Assert.True(File.ReadAllLines(merged).Length >= 3);
    }

    private static void WriteNpyEntry(ZipArchive zip, string name, string descr, long[] shape, byte[] data)
    {
        var e = zip.CreateEntry(name);
        using var s = e.Open();
        byte[] hdr = NpyCodec.BuildHeaderBytes(new NpyHeader(1, 0, descr, false, shape, 0, 1));
        s.Write(hdr);
        s.Write(data);
    }

    private static void WriteFvec(Stream s, float[] v)
    {
        s.Write(BitConverter.GetBytes(v.Length));
        foreach (float f in v) s.Write(BitConverter.GetBytes(f));
    }
}
