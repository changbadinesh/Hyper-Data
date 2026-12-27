using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using DataViewer.Core;
using DataViewer.Core.Formats.Arrays;
using DataViewer.Core.Memory;
using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;

string root = args.Length > 0 ? args[0] : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "sample_data"));
Directory.CreateDirectory(root);
Console.WriteLine($"Generating sample files in: {root}");

// 1. .npy (Arrays & Tensors)
{
    string dir = Path.Combine(root, "1_Arrays_And_Tensors");
    Directory.CreateDirectory(dir);

    // .npy
    string npyPath = Path.Combine(dir, "sample_embeddings.npy");
    var hdr = new NpyHeader(1, 0, "<f4", false, new long[] { 50, 8 }, 0, 4);
    using (var fs = File.Create(npyPath))
    {
        fs.Write(NpyCodec.BuildHeaderBytes(hdr));
        byte[] buf = new byte[4];
        for (int r = 0; r < 50; r++)
            for (int c = 0; c < 8; c++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(buf, (float)Math.Round(Math.Sin(r * 0.2 + c) * 10, 4));
                fs.Write(buf);
            }
    }

    // .npz
    string npzPath = Path.Combine(dir, "sample_archive.npz");
    if (File.Exists(npzPath)) File.Delete(npzPath);
    using (var zip = ZipFile.Open(npzPath, ZipArchiveMode.Create))
    {
        WriteNpyToZip(zip, "weights.npy", "<f4", new long[] { 4, 4 }, Enumerable.Range(0, 16).Select(i => (float)i * 0.5f).SelectMany(BitConverter.GetBytes).ToArray());
        WriteNpyToZip(zip, "biases.npy", "<f4", new long[] { 4 }, new float[] { 0.1f, -0.2f, 0.3f, -0.4f }.SelectMany(BitConverter.GetBytes).ToArray());
        WriteNpyToZip(zip, "ids.npy", "<i4", new long[] { 4 }, new int[] { 101, 102, 103, 104 }.SelectMany(BitConverter.GetBytes).ToArray());
    }

    // Sparse .npz (CSR)
    string sparsePath = Path.Combine(dir, "sample_sparse_csr.npz");
    if (File.Exists(sparsePath)) File.Delete(sparsePath);
    using (var zip = ZipFile.Open(sparsePath, ZipArchiveMode.Create))
    {
        WriteNpyToZip(zip, "format.npy", "|S3", System.Array.Empty<long>(), Encoding.ASCII.GetBytes("csr"));
        WriteNpyToZip(zip, "shape.npy", "<i8", new long[] { 2 }, new long[] { 5, 5 }.SelectMany(BitConverter.GetBytes).ToArray());
        WriteNpyToZip(zip, "data.npy", "<f4", new long[] { 6 }, new float[] { 1.1f, 2.2f, 3.3f, 4.4f, 5.5f, 6.6f }.SelectMany(BitConverter.GetBytes).ToArray());
        WriteNpyToZip(zip, "indices.npy", "<i4", new long[] { 6 }, new int[] { 0, 3, 1, 4, 2, 0 }.SelectMany(BitConverter.GetBytes).ToArray());
        WriteNpyToZip(zip, "indptr.npy", "<i4", new long[] { 6 }, new int[] { 0, 2, 3, 4, 5, 6 }.SelectMany(BitConverter.GetBytes).ToArray());
    }

    // .tfrecord (with valid masked CRC32C and tf.train.Example protobuf)
    string tfPath = Path.Combine(dir, "sample_records.tfrecord");
    using (var fs = File.Create(tfPath))
    {
        for (int i = 0; i < 10; i++)
        {
            byte[] payload = BuildSampleTfExample($"sample_item_{i}", i * 1.25f);
            byte[] lenBuf = BitConverter.GetBytes((ulong)payload.Length);
            fs.Write(lenBuf);
            fs.Write(BitConverter.GetBytes(Crc32C.ComputeMasked(lenBuf)));
            fs.Write(payload);
            fs.Write(BitConverter.GetBytes(Crc32C.ComputeMasked(payload)));
        }
    }

    // .h5 (HDF5 Superblock v0)
    string h5Path = Path.Combine(dir, "sample_dataset.h5");
    using (var fs = File.Create(h5Path))
    {
        byte[] h5 = new byte[128];
        byte[] sig = { 0x89, (byte)'H', (byte)'D', (byte)'F', 0x0D, 0x0A, 0x1A, 0x0A };
        sig.CopyTo(h5, 0);
        h5[8] = 0;  // superblock v0
        h5[13] = 8; // offset size
        h5[14] = 8; // length size
        fs.Write(h5);
    }
}

// 2. Columnar Tables & DBs
{
    string dir = Path.Combine(root, "2_Columnar_And_DBs");
    Directory.CreateDirectory(dir);

    // .parquet via DuckDB
    string pqPath = Path.Combine(dir, "sample_users.parquet");
    using (var conn = new DuckDBConnection("DataSource=:memory:"))
    {
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"COPY (SELECT i AS id, 'user_' || i AS username, round(sin(i) * 100, 2) AS score, (i % 2 = 0) AS active FROM range(1, 101) t(i)) TO '{pqPath.Replace("'", "''")}' (FORMAT PARQUET);";
        cmd.ExecuteNonQuery();
    }

    // .arrow and .feather
    var schema = new Schema.Builder()
        .Field(f => f.Name("id").DataType(Apache.Arrow.Types.Int32Type.Default))
        .Field(f => f.Name("label").DataType(Apache.Arrow.Types.StringType.Default))
        .Field(f => f.Name("score").DataType(Apache.Arrow.Types.FloatType.Default))
        .Build();
    var batch = new RecordBatch(schema, new IArrowArray[]
    {
        new Int32Array.Builder().AppendRange(new[] { 1, 2, 3, 4, 5 }).Build(),
        new StringArray.Builder().AppendRange(new[] { "cat", "dog", "bird", "fish", "fox" }).Build(),
        new FloatArray.Builder().AppendRange(new[] { 0.91f, 0.85f, 0.77f, 0.64f, 0.99f }).Build()
    }, 5);

    foreach (string ext in new[] { "sample_table.arrow", "sample_table.feather" })
    {
        using var fs = File.Create(Path.Combine(dir, ext));
        using var writer = new ArrowFileWriter(fs, schema, leaveOpen: true);
        await writer.WriteRecordBatchAsync(batch);
        await writer.WriteEndAsync();
    }

    // .sqlite & .db
    foreach (string dbName in new[] { "sample_app.sqlite", "sample_app.db" })
    {
        string dbPath = Path.Combine(dir, dbName);
        if (File.Exists(dbPath)) File.Delete(dbPath);
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE documents (id INTEGER PRIMARY KEY, title TEXT, category TEXT, score REAL);
            INSERT INTO documents (title, category, score) VALUES
                ('Attention Is All You Need', 'ML', 0.99),
                ('FlashAttention-2', 'Systems', 0.97),
                ('DuckDB Out-of-Core Execution', 'Databases', 0.96),
                ('HNSW Vector Indexing', 'Search', 0.95);
            CREATE TABLE metrics (step INTEGER, loss REAL, lr REAL);
            INSERT INTO metrics VALUES (100, 1.42, 0.001), (200, 0.89, 0.0005), (300, 0.41, 0.0001);
            """;
        cmd.ExecuteNonQuery();
    }

    // .lance folder
    string lanceDir = Path.Combine(dir, "sample_lance_dataset");
    Directory.CreateDirectory(Path.Combine(lanceDir, "_versions"));
    Directory.CreateDirectory(Path.Combine(lanceDir, "data"));
    File.WriteAllBytes(Path.Combine(lanceDir, "_versions", "1.manifest"), Encoding.UTF8.GetBytes("LANCE_MANIFEST_V1"));
    File.WriteAllBytes(Path.Combine(lanceDir, "data", "fragment_0.lance"), new byte[256]);
}

// 3. Model Weights & Graphs
{
    string dir = Path.Combine(root, "3_Model_Weights_And_Graphs");
    Directory.CreateDirectory(dir);

    // .safetensors
    string stPath = Path.Combine(dir, "sample_model.safetensors");
    string meta = "{\"__metadata__\":{\"format\":\"pt\",\"author\":\"HyperData\"},\"encoder.weight\":{\"dtype\":\"F32\",\"shape\":[4,4],\"data_offsets\":[0,64]},\"encoder.bias\":{\"dtype\":\"F32\",\"shape\":[4],\"data_offsets\":[64,80]}}";
    byte[] metaBytes = Encoding.UTF8.GetBytes(meta);
    using (var fs = File.Create(stPath))
    {
        fs.Write(BitConverter.GetBytes((ulong)metaBytes.Length));
        fs.Write(metaBytes);
        for (int i = 0; i < 20; i++)
            fs.Write(BitConverter.GetBytes((i + 1) * 0.125f));
    }

    // .onnx (valid ModelProto -> GraphProto -> NodeProto)
    string onnxPath = Path.Combine(dir, "sample_graph.onnx");
    File.WriteAllBytes(onnxPath, BuildSampleOnnx());

    // .pb (Protobuf GraphDef)
    string pbPath = Path.Combine(dir, "sample_graph.pb");
    File.WriteAllBytes(pbPath, BuildProtoFieldBytes(1, BuildProtoFieldString(1, "Placeholder")));

    // .pt and .pth (PyTorch ZIP + data.pkl)
    byte[] samplePkl = BuildSamplePickle();
    foreach (string ext in new[] { "sample_checkpoint.pt", "sample_checkpoint.pth" })
    {
        string ptPath = Path.Combine(dir, ext);
        if (File.Exists(ptPath)) File.Delete(ptPath);
        using var zip = ZipFile.Open(ptPath, ZipArchiveMode.Create);
        var pklEntry = zip.CreateEntry("archive/data.pkl");
        using (var s = pklEntry.Open()) s.Write(samplePkl);
        var tensorEntry = zip.CreateEntry("archive/data/0");
        using (var s = tensorEntry.Open())
            for (int i = 0; i < 16; i++) s.Write(BitConverter.GetBytes((float)i));
    }

    // .pkl, .joblib, .gpickle
    File.WriteAllBytes(Path.Combine(dir, "sample_dict.pkl"), samplePkl);
    File.WriteAllBytes(Path.Combine(dir, "sample_pipeline.joblib"), samplePkl);
    File.WriteAllBytes(Path.Combine(dir, "sample_graph.gpickle"), samplePkl);
}

// 4. Vector Indexes & Local DBs
{
    string dir = Path.Combine(root, "4_Vector_Indexes_And_DBs");
    Directory.CreateDirectory(dir);

    // .fvecs
    using (var fs = File.Create(Path.Combine(dir, "sample_vectors.fvecs")))
    {
        for (int i = 0; i < 25; i++)
        {
            fs.Write(BitConverter.GetBytes(8));
            for (int d = 0; d < 8; d++)
                fs.Write(BitConverter.GetBytes((float)Math.Cos(i + d * 0.5)));
        }
    }

    // .ivecs
    using (var fs = File.Create(Path.Combine(dir, "sample_ids.ivecs")))
    {
        for (int i = 0; i < 20; i++)
        {
            fs.Write(BitConverter.GetBytes(4));
            for (int d = 0; d < 4; d++)
                fs.Write(BitConverter.GetBytes(i * 10 + d));
        }
    }

    // .bvecs
    using (var fs = File.Create(Path.Combine(dir, "sample_bytes.bvecs")))
    {
        for (int i = 0; i < 20; i++)
        {
            fs.Write(BitConverter.GetBytes(8));
            for (int d = 0; d < 8; d++)
                fs.WriteByte((byte)((i * 7 + d * 13) % 256));
        }
    }

    // FAISS .index & .faiss
    foreach (string ext in new[] { "sample_faiss.index", "sample_faiss.faiss" })
    {
        using var fs = File.Create(Path.Combine(dir, ext));
        fs.Write(Encoding.ASCII.GetBytes("IxFl")); // IndexFlatL2 FourCC
        fs.Write(BitConverter.GetBytes(128));      // d = 128
        fs.Write(BitConverter.GetBytes(5000L));    // ntotal = 5000
        fs.Write(new byte[64]);
    }

    // HNSWlib .bin
    using (var fs = File.Create(Path.Combine(dir, "sample_hnsw.bin")))
    {
        fs.Write(BitConverter.GetBytes(0UL));     // offsetLevel0
        fs.Write(BitConverter.GetBytes(10000UL)); // max_elements
        fs.Write(BitConverter.GetBytes(2500UL));  // cur_element_count
        fs.Write(BitConverter.GetBytes(544UL));   // size_data_per_element
        fs.Write(BitConverter.GetBytes(520UL));   // label_offset
        fs.Write(BitConverter.GetBytes(16UL));    // offsetData
        fs.Write(new byte[64]);
    }

    // Annoy .ann
    File.WriteAllBytes(Path.Combine(dir, "sample_annoy.ann"), new byte[128]);

    // ChromaDB folder
    string chromaDir = Path.Combine(dir, "sample_chroma_db");
    Directory.CreateDirectory(chromaDir);
    using (var conn = new SqliteConnection($"Data Source={Path.Combine(chromaDir, "chroma.sqlite3")}"))
    {
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS collections (id TEXT, name TEXT, dimension INTEGER); DELETE FROM collections; INSERT INTO collections VALUES ('col-1', 'docs_embeddings', 384);";
        cmd.ExecuteNonQuery();
    }

    // Qdrant folder
    string qdrantDir = Path.Combine(dir, "sample_qdrant_db");
    Directory.CreateDirectory(qdrantDir);
    File.WriteAllText(Path.Combine(qdrantDir, "collection.json"), "{\"vectors\":{\"size\":768,\"distance\":\"Cosine\"}}");

    // Raw Binary
    File.WriteAllBytes(Path.Combine(dir, "sample_binary_dump.dat"), Enumerable.Range(0, 256).Select(i => (byte)i).ToArray());
}

// 5. Plain Text, Configs, Simple Graphs, Text Embeddings, Geometry
{
    string dir = Path.Combine(root, "5_Plain_Text_And_Configs");
    Directory.CreateDirectory(dir);

    File.WriteAllText(Path.Combine(dir, "notes.txt"), "0 0.512 0.384 0.120 0.240\n1 0.210 0.650 0.080 0.150\n");
    File.WriteAllText(Path.Combine(dir, "requirements.txt"), "numpy>=1.26.0\npyarrow>=16.0.0\nduckdb>=1.1.0\nsafetensors>=0.4.3\n");
    File.WriteAllText(Path.Combine(dir, "config.yaml"), "model:\n  name: llama-3-8b\n  hidden_size: 4096\ntraining:\n  lr: 3e-4\n  epochs: 3\n");
    File.WriteAllText(Path.Combine(dir, "config.yml"), "dataset: kaggle_vqcc\nbatch_size: 64\nfp16: true\n");
    File.WriteAllText(Path.Combine(dir, "pyproject.toml"), "[project]\nname = \"hyperdata-demo\"\nversion = \"0.1.0\"\ndependencies = [\"numpy\", \"duckdb\"]\n");
    File.WriteAllText(Path.Combine(dir, "call_graph.dot"), "digraph G {\n  main -> load_data;\n  load_data -> parse_kmb;\n  parse_kmb -> render_circuit;\n}\n");
    File.WriteAllText(Path.Combine(dir, "network.gml"), "graph [\n  directed 1\n  node [ id 0 label \"Input\" ]\n  node [ id 1 label \"Hidden\" ]\n  edge [ source 0 target 1 weight 0.85 ]\n]\n");
    File.WriteAllText(Path.Combine(dir, "glove_mini.vec"), "3 4\nking 0.51 0.23 -0.11 0.88\nqueen 0.49 0.25 -0.09 0.91\napple -0.32 0.77 0.14 -0.05\n");
    File.WriteAllText(Path.Combine(dir, "cube.obj"), "v 0 0 0\nv 1 0 0\nv 1 1 0\nv 0 1 0\nf 1 2 3 4\n");
    File.WriteAllText(Path.Combine(dir, "region.wkt"), "POLYGON ((30 10, 40 40, 20 40, 10 20, 30 10))\n");
}

// 6. Delimited Tables, Structured JSON/JSONL/XML, SBOM, Lockfiles, Static Analysis & Graphs
{
    string dir = Path.Combine(root, "6_Delimited_Structured_And_Graphs");
    Directory.CreateDirectory(dir);

    File.WriteAllText(Path.Combine(dir, "submission.csv"), "id,prompt_id,model,score,label\n1,p_01,gemini,0.98,positive\n2,p_02,llama,0.91,neutral\n3,p_03,qwen,0.95,positive\n");
    File.WriteAllText(Path.Combine(dir, "edges.tsv"), "src\tdst\tweight\nnode_a\tnode_b\t0.92\nnode_b\tnode_c\t0.77\n");
    File.WriteAllText(Path.Combine(dir, "annotations.json"), "{\"images\":[{\"id\":1,\"file\":\"img1.png\"}],\"annotations\":[{\"id\":10,\"category\":\"cat\",\"bbox\":[10,20,50,60]}]}");
    File.WriteAllText(Path.Combine(dir, "corpus.jsonl"), "{\"id\":1,\"text\":\"Hello world\"}\n{\"id\":2,\"text\":\"Quantum circuit KMB\"}\n{\"id\":3,\"text\":\"Out-of-core DuckDB\"}\n");
    File.WriteAllText(Path.Combine(dir, "events.ndjson"), "{\"ts\":1000,\"event\":\"open\"}\n{\"ts\":1005,\"event\":\"save\"}\n");
    File.WriteAllText(Path.Combine(dir, "config.xml"), "<experiment name=\"vqcc\"><param key=\"qubits\">97</param><param key=\"gates\">62160</param></experiment>");

    // SBOM & Lockfiles
    File.WriteAllText(Path.Combine(dir, "sbom.cdx.json"), "{\"bomFormat\":\"CycloneDX\",\"specVersion\":\"1.5\",\"components\":[{\"name\":\"duckdb\",\"version\":\"1.5.6\"}]}");
    File.WriteAllText(Path.Combine(dir, "sbom.cdx.xml"), "<bom xmlns=\"http://cyclonedx.org/schema/bom/1.5\"><components><component type=\"library\"><name>duckdb</name></component></components></bom>");
    File.WriteAllText(Path.Combine(dir, "sbom.spdx.json"), "{\"spdxVersion\":\"SPDX-2.3\",\"name\":\"hyperdata\",\"packages\":[{\"name\":\"numpy\",\"versionInfo\":\"1.26.4\"}]}");
    File.WriteAllText(Path.Combine(dir, "sbom.spdx"), "SPDXVersion: SPDX-2.3\nPackageName: hyperdata\nPackageVersion: 1.0.0\n");
    File.WriteAllText(Path.Combine(dir, "package-lock.json"), "{\"name\":\"demo\",\"lockfileVersion\":3,\"packages\":{\"\":{\"version\":\"1.0.0\"}}}");
    File.WriteAllText(Path.Combine(dir, "poetry.lock"), "[[package]]\nname = \"numpy\"\nversion = \"1.26.4\"\n");
    File.WriteAllText(Path.Combine(dir, "uv.lock"), "version = 1\n[[package]]\nname = \"duckdb\"\nversion = \"1.1.0\"\n");
    File.WriteAllText(Path.Combine(dir, "yarn.lock"), "# yarn lockfile v1\nlodash@^4.17.21:\n  version \"4.17.21\"\n");

    // Static Analysis & Graph XML/JSON + Geo/SVG
    File.WriteAllText(Path.Combine(dir, "report.sarif"), "{\"version\":\"2.1.0\",\"runs\":[{\"tool\":{\"driver\":{\"name\":\"Analyzer\"}},\"results\":[{\"ruleId\":\"SEC01\",\"level\":\"warning\"}]}]}");
    File.WriteAllText(Path.Combine(dir, "graph.graphml"), "<graphml><graph id=\"G\" edgedefault=\"directed\"><node id=\"n0\"/><node id=\"n1\"/><edge source=\"n0\" target=\"n1\"/></graph></graphml>");
    File.WriteAllText(Path.Combine(dir, "graph.gexf"), "<gexf version=\"1.2\"><graph mode=\"static\"><nodes><node id=\"0\" label=\"A\"/></nodes><edges/></graph></gexf>");
    File.WriteAllText(Path.Combine(dir, "graph.cyjs"), "{\"elements\":{\"nodes\":[{\"data\":{\"id\":\"a\"}}],\"edges\":[]}}");
    File.WriteAllText(Path.Combine(dir, "shape.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"100\" height=\"100\"><circle cx=\"50\" cy=\"50\" r=\"40\" fill=\"#3B82F6\"/></svg>");
    File.WriteAllText(Path.Combine(dir, "map.geojson"), "{\"type\":\"FeatureCollection\",\"features\":[{\"type\":\"Feature\",\"geometry\":{\"type\":\"Point\",\"coordinates\":[85.324,27.717]}}]}");
    File.WriteAllText(Path.Combine(dir, "places.kml"), "<kml><Document><Placemark><name>Kathmandu</name><Point><coordinates>85.324,27.717,0</coordinates></Point></Placemark></Document></kml>");
}

// 7. Media, Geo & Archives
{
    string dir = Path.Combine(root, "7_Media_Geo_And_Archives");
    Directory.CreateDirectory(dir);

    // Valid 1x1 PNG
    byte[] png1x1 = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
    File.WriteAllBytes(Path.Combine(dir, "sample.png"), png1x1);

    // Minimal JPEG SOF0 header
    File.WriteAllBytes(Path.Combine(dir, "sample.jpg"), new byte[] { 0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x10, 0x00, 0x20, 0x01, 0x01, 0x11, 0x00, 0xFF, 0xD9 });

    // Valid 16-bit PCM WAV (100 samples)
    using (var fs = File.Create(Path.Combine(dir, "sample.wav")))
    {
        fs.Write(Encoding.ASCII.GetBytes("RIFF"));
        fs.Write(BitConverter.GetBytes(36 + 200));
        fs.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        fs.Write(BitConverter.GetBytes(16));
        fs.Write(BitConverter.GetBytes((short)1)); // PCM
        fs.Write(BitConverter.GetBytes((short)1)); // mono
        fs.Write(BitConverter.GetBytes(16000));    // 16kHz
        fs.Write(BitConverter.GetBytes(32000));
        fs.Write(BitConverter.GetBytes((short)2));
        fs.Write(BitConverter.GetBytes((short)16));
        fs.Write(Encoding.ASCII.GetBytes("data"));
        fs.Write(BitConverter.GetBytes(200));
        for (int i = 0; i < 100; i++)
            fs.Write(BitConverter.GetBytes((short)(Math.Sin(i * 0.2) * 10000)));
    }

    // Minimal MP4 ftyp + mdat boxes
    using (var fs = File.Create(Path.Combine(dir, "sample.mp4")))
    {
        fs.Write(new byte[] { 0, 0, 0, 20 }); fs.Write(Encoding.ASCII.GetBytes("ftypisom")); fs.Write(new byte[8]);
        fs.Write(new byte[] { 0, 0, 0, 16 }); fs.Write(Encoding.ASCII.GetBytes("mdat")); fs.Write(new byte[8]);
    }

    // GeoPackage (.gpkg = SQLite)
    string gpkgPath = Path.Combine(dir, "sample.gpkg");
    if (File.Exists(gpkgPath)) File.Delete(gpkgPath);
    using (var conn = new SqliteConnection($"Data Source={gpkgPath}"))
    {
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE gpkg_contents (table_name TEXT, data_type TEXT); INSERT INTO gpkg_contents VALUES ('roads', 'features');";
        cmd.ExecuteNonQuery();
    }

    // Shapefile (.shp)
    byte[] shp = new byte[120];
    BinaryPrimitives.WriteInt32BigEndian(shp.AsSpan(0, 4), 9994);
    BinaryPrimitives.WriteInt32LittleEndian(shp.AsSpan(32, 4), 1); // Point
    BinaryPrimitives.WriteDoubleLittleEndian(shp.AsSpan(36, 8), -10.0);
    BinaryPrimitives.WriteDoubleLittleEndian(shp.AsSpan(44, 8), -20.0);
    BinaryPrimitives.WriteDoubleLittleEndian(shp.AsSpan(52, 8), 10.0);
    BinaryPrimitives.WriteDoubleLittleEndian(shp.AsSpan(60, 8), 20.0);
    BinaryPrimitives.WriteInt32BigEndian(shp.AsSpan(100, 4), 1); // Record 1
    BinaryPrimitives.WriteInt32BigEndian(shp.AsSpan(104, 4), 6); // 12 bytes
    File.WriteAllBytes(Path.Combine(dir, "sample.shp"), shp);

    // ZIP Archive
    string zipSample = Path.Combine(dir, "sample.zip");
    if (File.Exists(zipSample)) File.Delete(zipSample);
    using (var z = ZipFile.Open(zipSample, ZipArchiveMode.Create))
    {
        var e = z.CreateEntry("readme.txt");
        using var s = e.Open();
        s.Write(Encoding.UTF8.GetBytes("Hello from ZIP archive!"));
    }

    // TAR Archive
    using (var fs = File.Create(Path.Combine(dir, "sample.tar")))
    using (var tw = new System.Formats.Tar.TarWriter(fs))
    {
        var te = new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, "hello.txt")
        {
            DataStream = new MemoryStream(Encoding.UTF8.GetBytes("Hello from TAR!"))
        };
        tw.WriteEntry(te);
    }

    // 7z Header
    byte[] sz7 = new byte[32];
    new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0x00, 0x04 }.CopyTo(sz7, 0);
    File.WriteAllBytes(Path.Combine(dir, "sample.7z"), sz7);
}

// 8. Medical AI, DNA/Bioinformatics, LLM GGUF, Stock Prediction, Quantum QASM
{
    string dir = Path.Combine(root, "8_Medical_DNA_LLM_Stock_Quantum");
    Directory.CreateDirectory(dir);

    // DICOM (.dcm)
    using (var fs = File.Create(Path.Combine(dir, "sample_mri.dcm")))
    {
        fs.Write(new byte[128]);
        fs.Write(Encoding.ASCII.GetBytes("DICM"));
        // (0008,0060) CS Modality = "MR"
        fs.Write(BitConverter.GetBytes((ushort)0x0008)); fs.Write(BitConverter.GetBytes((ushort)0x0060));
        fs.Write(Encoding.ASCII.GetBytes("CS")); fs.Write(BitConverter.GetBytes((ushort)2));
        fs.Write(Encoding.ASCII.GetBytes("MR"));
        // (0028,0010) US Rows = 256
        fs.Write(BitConverter.GetBytes((ushort)0x0028)); fs.Write(BitConverter.GetBytes((ushort)0x0010));
        fs.Write(Encoding.ASCII.GetBytes("US")); fs.Write(BitConverter.GetBytes((ushort)2));
        fs.Write(BitConverter.GetBytes((ushort)256));
    }

    // NIfTI-1 (.nii)
    byte[] nii = new byte[348];
    BinaryPrimitives.WriteInt32LittleEndian(nii.AsSpan(0, 4), 348);
    BinaryPrimitives.WriteInt16LittleEndian(nii.AsSpan(40, 2), 3);
    BinaryPrimitives.WriteInt16LittleEndian(nii.AsSpan(42, 2), 128);
    BinaryPrimitives.WriteInt16LittleEndian(nii.AsSpan(44, 2), 128);
    BinaryPrimitives.WriteInt16LittleEndian(nii.AsSpan(46, 2), 64);
    BinaryPrimitives.WriteInt16LittleEndian(nii.AsSpan(70, 2), 16); // float32
    BinaryPrimitives.WriteInt16LittleEndian(nii.AsSpan(72, 2), 32);
    BinaryPrimitives.WriteSingleLittleEndian(nii.AsSpan(80, 4), 1.5f);
    BinaryPrimitives.WriteSingleLittleEndian(nii.AsSpan(84, 4), 1.5f);
    BinaryPrimitives.WriteSingleLittleEndian(nii.AsSpan(88, 4), 2.0f);
    Encoding.ASCII.GetBytes("n+1\0").CopyTo(nii, 344);
    File.WriteAllBytes(Path.Combine(dir, "sample_brain.nii"), nii);

    // DNA / Bioinformatics
    File.WriteAllText(Path.Combine(dir, "sample_genome.fasta"), ">chr1_region_1 Homo sapiens\nATGGCTAGCGTACGATCGATCGATCGATCGATCGATCGTAGCTAGCTAG\n>chr1_region_2 Homo sapiens\nGCGCGCATATATAGCGCTAGCTAGCTAGCATCGATCGTAGCTAGCTAGC\n");
    File.WriteAllText(Path.Combine(dir, "sample_reads.fastq"), "@READ_001\nATGGCTAGCGTACGATCGAT\n+\nIIIIIIIIIIIIIIHHHHGG\n@READ_002\nGCGCGCATATATAGCGCTAG\n+\nHHHHGGGGFFFFEEEECCCC\n");
    File.WriteAllText(Path.Combine(dir, "sample_variants.vcf"), "##fileformat=VCFv4.2\n#CHROM\tPOS\tID\tREF\tALT\tQUAL\tFILTER\nchr1\t10523\trs12345\tA\tG\t99.5\tPASS\nchr2\t44810\trs67890\tC\tT\t85.0\tPASS\n");
    File.WriteAllText(Path.Combine(dir, "sample_regions.bed"), "chr1\t1000\t2500\tpromoter_A\t900\nchr1\t5000\t7500\tenhancer_B\t750\n");
    File.WriteAllText(Path.Combine(dir, "sample_annotations.gff"), "##gff-version 3\nchr1\tRefSeq\tgene\t1000\t5000\t.\t+\t.\tID=gene1;Name=BRCA1\n");

    // GGUF LLM Header
    using (var fs = File.Create(Path.Combine(dir, "sample_llm.gguf")))
    {
        fs.Write(Encoding.ASCII.GetBytes("GGUF"));
        fs.Write(BitConverter.GetBytes(3u));   // version 3
        fs.Write(BitConverter.GetBytes(291UL)); // tensor_count
        fs.Write(BitConverter.GetBytes(1UL));   // kv_count
        byte[] k = Encoding.UTF8.GetBytes("general.architecture");
        fs.Write(BitConverter.GetBytes((ulong)k.Length)); fs.Write(k);
        fs.Write(BitConverter.GetBytes(8u)); // string type
        byte[] v = Encoding.UTF8.GetBytes("llama");
        fs.Write(BitConverter.GetBytes((ulong)v.Length)); fs.Write(v);
    }

    // Stock Prediction OHLCV
    File.WriteAllText(Path.Combine(dir, "stock_ohlcv.csv"), "date,ticker,open,high,low,close,volume\n2026-12-20,NVDA,135.2,138.9,134.5,137.8,42100000\n2026-12-21,NVDA,138.0,141.2,137.1,140.5,48900000\n2026-12-22,NVDA,140.5,142.0,136.0,136.8,51200000\n");

    // OpenQASM Quantum Circuit
    File.WriteAllText(Path.Combine(dir, "bell_state.qasm"), "OPENQASM 2.0;\ninclude \"qelib1.inc\";\nqreg q[3];\ncreg c[3];\nh q[0];\ncx q[0],q[1];\nccx q[0],q[1],q[2];\nmeasure q[0] -> c[0];\n");

    // Protein 3D Structure (.pdb)
    File.WriteAllText(Path.Combine(dir, "sample_protein.pdb"),
        "HEADER    HYDROLASE                               27-DEC-26   1HDP\n" +
        "TITLE     SAMPLE ALPHA HELIX BACKBONE\n" +
        "ATOM      1  N   ALA A   1       1.200   0.500   0.000  1.00 95.20           N\n" +
        "ATOM      2  CA  ALA A   1       2.100   1.600   0.400  1.00 96.40           C\n" +
        "ATOM      3  C   ALA A   1       3.400   1.100   0.900  1.00 94.80           C\n" +
        "ATOM      4  O   ALA A   1       3.600   0.000   1.400  1.00 93.10           O\n" +
        "ATOM      5  CA  GLY A   2       4.500   2.100   1.600  1.00 97.10           C\n" +
        "ATOM      6  CA  LEU A   3       5.100   3.400   0.800  1.00 95.90           C\n" +
        "ATOM      7  CA  VAL A   4       3.900   4.500   0.200  1.00 94.50           C\n" +
        "END\n");
}

// Verify every generated file/folder opens cleanly via SessionFactory
Console.WriteLine("\nVerifying all generated files with SessionFactory.Open():");
foreach (string item in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
{
    if (item.Contains("sample_lance_dataset") || item.Contains("sample_chroma_db") || item.Contains("sample_qdrant_db"))
        continue;
    using var s = SessionFactory.Open(item);
    Console.WriteLine($"  [OK] {Path.GetRelativePath(root, item)} -> {s.Summary.FormatName} ({s.Summary.ParseTimeMs:F2} ms)");
}
foreach (string folder in new[]
{
    Path.Combine(root, "2_Columnar_And_DBs", "sample_lance_dataset"),
    Path.Combine(root, "4_Vector_Indexes_And_DBs", "sample_chroma_db"),
    Path.Combine(root, "4_Vector_Indexes_And_DBs", "sample_qdrant_db")
})
{
    using var s = SessionFactory.Open(folder);
    Console.WriteLine($"  [OK] {Path.GetRelativePath(root, folder)}\\ -> {s.Summary.FormatName} ({s.Summary.ParseTimeMs:F2} ms)");
}

static void WriteNpyToZip(ZipArchive zip, string name, string descr, long[] shape, byte[] data)
{
    var e = zip.CreateEntry(name);
    using var s = e.Open();
    s.Write(NpyCodec.BuildHeaderBytes(new NpyHeader(1, 0, descr, false, shape, 0, 1)));
    s.Write(data);
}

static byte[] BuildSampleTfExample(string label, float score)
{
    // Feature 1: "label" -> bytes_list
    byte[] f1 = BuildProtoFieldBytes(1, BuildProtoFieldBytes(1, Encoding.UTF8.GetBytes(label)));
    byte[] kv1 = Concat(BuildProtoFieldString(1, "label"), BuildProtoFieldBytes(2, f1));
    // Feature 2: "score" -> float_list
    byte[] f2 = BuildProtoFieldBytes(2, BitConverter.GetBytes(score));
    byte[] kv2 = Concat(BuildProtoFieldString(1, "score"), BuildProtoFieldBytes(2, f2));
    byte[] features = Concat(BuildProtoFieldBytes(1, kv1), BuildProtoFieldBytes(1, kv2));
    return BuildProtoFieldBytes(1, features);
}

static byte[] BuildSampleOnnx()
{
    byte[] node1 = Concat(
        BuildProtoFieldString(1, "X"),
        BuildProtoFieldString(1, "W"),
        BuildProtoFieldString(2, "H"),
        BuildProtoFieldString(3, "matmul_0"),
        BuildProtoFieldString(4, "MatMul"));
    byte[] node2 = Concat(
        BuildProtoFieldString(1, "H"),
        BuildProtoFieldString(2, "Y"),
        BuildProtoFieldString(3, "relu_0"),
        BuildProtoFieldString(4, "Relu"));
    byte[] graph = Concat(
        BuildProtoFieldBytes(1, node1),
        BuildProtoFieldBytes(1, node2),
        BuildProtoFieldString(2, "SampleMLP"));
    return Concat(
        BuildProtoFieldVarint(1, 9), // ir_version = 9
        BuildProtoFieldString(2, "HyperDataGenerator"),
        BuildProtoFieldString(3, "1.0"),
        BuildProtoFieldBytes(7, graph));
}

static byte[] BuildSamplePickle()
{
    using var ms = new MemoryStream();
    ms.WriteByte(0x80); ms.WriteByte(0x04); // PROTO 4
    ms.WriteByte((byte)'}');                // EMPTY_DICT
    foreach (var s in new[] { "layer1.weight", "layer1.bias", "epoch", "optimizer" })
    {
        byte[] b = Encoding.UTF8.GetBytes(s);
        ms.WriteByte(0x8C); // SHORT_BINUNICODE
        ms.WriteByte((byte)b.Length);
        ms.Write(b);
    }
    ms.WriteByte(0x2E); // STOP
    return ms.ToArray();
}

static byte[] BuildProtoFieldVarint(int field, ulong val)
{
    using var ms = new MemoryStream();
    WriteVarint(ms, (ulong)((field << 3) | 0));
    WriteVarint(ms, val);
    return ms.ToArray();
}

static byte[] BuildProtoFieldString(int field, string s) => BuildProtoFieldBytes(field, Encoding.UTF8.GetBytes(s));

static byte[] BuildProtoFieldBytes(int field, byte[] data)
{
    using var ms = new MemoryStream();
    WriteVarint(ms, (ulong)((field << 3) | 2));
    WriteVarint(ms, (ulong)data.Length);
    ms.Write(data);
    return ms.ToArray();
}

static void WriteVarint(Stream s, ulong v)
{
    while (v >= 0x80) { s.WriteByte((byte)((v & 0x7F) | 0x80)); v >>= 7; }
    s.WriteByte((byte)v);
}

static byte[] Concat(params byte[][] parts)
{
    byte[] res = new byte[parts.Sum(p => p.Length)];
    int off = 0;
    foreach (var p in parts) { p.CopyTo(res, off); off += p.Length; }
    return res;
}
