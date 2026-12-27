using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using DataViewer.Core.Memory;

namespace DataViewer.Core.Formats;

public enum DetectedFormat
{
    UnknownBinary,
    Npy,
    Npz,
    SparseNpz,
    Hdf5,
    TfRecord,
    Parquet,
    ArrowOrFeather,
    LanceFolder,
    Sqlite,
    Safetensors,
    Onnx,
    TensorFlowPb,
    PyTorchCheckpoint,
    Pickle,
    Joblib,
    GPickle,
    Fvecs,
    Ivecs,
    Bvecs,
    FaissIndex,
    HnswlibBin,
    AnnoyIndex,
    ChromaFolder,
    QdrantFolder,
    MilvusLite,
    Kmb,
    Kmx,
    PlainText,
    VecText,
    Csv,
    Tsv,
    Json,
    Jsonl,
    Xml,
    Png,
    Jpeg,
    Wav,
    Mp4,
    GeoPackage,
    Shapefile,
    ZipArchive,
    TarArchive,
    SevenZip,
    Dicom,
    Nifti,
    Fasta,
    Fastq,
    Vcf,
    Bed,
    Gff,
    Gguf,
    Qasm,
    Pdb,
    Xlsx
}

public static class FormatDetector
{
    public static DetectedFormat Detect(string path)
    {
        if (Directory.Exists(path))
            return DetectFolder(path);

        if (!File.Exists(path))
            throw new FileNotFoundException("File or directory not found.", path);

        string ext = Path.GetExtension(path).ToLowerInvariant();
        Span<byte> header = stackalloc byte[64];
        int read = 0;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            read = fs.Read(header);
        }
        var h = header[..read];

        // 1. Magic-byte based detection (highest reliability)
        if (h.Length >= 6 && h[0] == 0x93 && h[1] == (byte)'N' && h[2] == (byte)'U' && h[3] == (byte)'M' && h[4] == (byte)'P' && h[5] == (byte)'Y')
            return DetectedFormat.Npy;

        if (h.Length >= 8 && h[0] == 0x89 && h[1] == (byte)'H' && h[2] == (byte)'D' && h[3] == (byte)'F' && h[4] == 0x0D && h[5] == 0x0A && h[6] == 0x1A && h[7] == 0x0A)
            return DetectedFormat.Hdf5;

        if (h.Length >= 16 && Encoding.ASCII.GetString(h[..15]) == "SQLite format 3")
            return ext == ".milvus" ? DetectedFormat.MilvusLite : ext == ".gpkg" ? DetectedFormat.GeoPackage : DetectedFormat.Sqlite;

        if (h.Length >= 4 && Encoding.ASCII.GetString(h[..4]) == "PAR1")
            return DetectedFormat.Parquet;

        if (h.Length >= 6 && (Encoding.ASCII.GetString(h[..6]) == "ARROW1" || Encoding.ASCII.GetString(h[..4]) == "FEA1"))
            return DetectedFormat.ArrowOrFeather;

        // ZIP-based: .npz, Sparse .npz, .pt/.pth, .zip
        if (h.Length >= 4 && h[0] == 0x50 && h[1] == 0x4B && h[2] == 0x03 && h[3] == 0x04)
        {
            if (ext is ".pt" or ".pth")
                return DetectedFormat.PyTorchCheckpoint;
            if (ext == ".npz" || IsNpzArchive(path))
                return IsSparseNpz(path) ? DetectedFormat.SparseNpz : DetectedFormat.Npz;
            if (ext == ".zip")
                return DetectedFormat.ZipArchive;
            if (ext == ".xlsx")
                return DetectedFormat.Xlsx;
        }

        if (h.Length >= 8 && h[0] == 0x89 && h[1] == (byte)'P' && h[2] == (byte)'N' && h[3] == (byte)'G')
            return DetectedFormat.Png;
        if (h.Length >= 3 && h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF)
            return DetectedFormat.Jpeg;
        if (h.Length >= 12 && Encoding.ASCII.GetString(h[..4]) == "RIFF" && Encoding.ASCII.GetString(h.Slice(8, 4)) == "WAVE")
            return DetectedFormat.Wav;
        if (h.Length >= 8 && Encoding.ASCII.GetString(h.Slice(4, 4)) == "ftyp")
            return DetectedFormat.Mp4;
        if (h.Length >= 6 && h[0] == 0x37 && h[1] == 0x7A && h[2] == 0xBC && h[3] == 0xAF && h[4] == 0x27 && h[5] == 0x1C)
            return DetectedFormat.SevenZip;
        if (h.Length >= 4 && Encoding.ASCII.GetString(h[..4]) == "GGUF")
            return DetectedFormat.Gguf;

        // Safetensors: 8-byte LE uint64 headerLen followed by '{' JSON
        if (ext == ".safetensors" || (h.Length >= 10 && CheckSafetensorsHeader(h, new FileInfo(path).Length)))
            return DetectedFormat.Safetensors;

        // Extension + structural checks
        return ext switch
        {
            ".tfrecord" or ".tfrecords" => DetectedFormat.TfRecord,
            ".onnx" => DetectedFormat.Onnx,
            ".pb" => DetectedFormat.TensorFlowPb,
            ".pt" or ".pth" => DetectedFormat.PyTorchCheckpoint,
            ".pkl" or ".pickle" => DetectedFormat.Pickle,
            ".joblib" => DetectedFormat.Joblib,
            ".gpickle" => DetectedFormat.GPickle,
            ".fvecs" => DetectedFormat.Fvecs,
            ".ivecs" => DetectedFormat.Ivecs,
            ".bvecs" => DetectedFormat.Bvecs,
            ".index" or ".faiss" => DetectedFormat.FaissIndex,
            ".bin" when LooksLikeHnswlib(h, new FileInfo(path).Length) => DetectedFormat.HnswlibBin,
            ".ann" => DetectedFormat.AnnoyIndex,
            ".sqlite" or ".db" or ".sqlite3" => DetectedFormat.Sqlite,
            ".parquet" => DetectedFormat.Parquet,
            ".feather" or ".arrow" => DetectedFormat.ArrowOrFeather,
            ".h5" or ".hdf5" => DetectedFormat.Hdf5,
            ".kmb" => DetectedFormat.Kmb,
            ".kmx" => DetectedFormat.Kmx,
            ".csv" => DetectedFormat.Csv,
            ".tsv" => DetectedFormat.Tsv,
            ".json" or ".sarif" or ".cyjs" or ".geojson" => DetectedFormat.Json,
            ".jsonl" or ".ndjson" => DetectedFormat.Jsonl,
            ".xml" or ".graphml" or ".gexf" or ".kml" or ".svg" => DetectedFormat.Xml,
            ".vec" => DetectedFormat.VecText,
            ".txt" or ".yaml" or ".yml" or ".toml" or ".dot" or ".gml" or ".obj" or ".wkt" or ".lock" or ".spdx" or ".log" => DetectedFormat.PlainText,
            ".png" => DetectedFormat.Png,
            ".jpg" or ".jpeg" => DetectedFormat.Jpeg,
            ".wav" => DetectedFormat.Wav,
            ".mp4" => DetectedFormat.Mp4,
            ".gpkg" => DetectedFormat.GeoPackage,
            ".shp" => DetectedFormat.Shapefile,
            ".zip" => DetectedFormat.ZipArchive,
            ".tar" or ".tgz" or ".gz" when !path.EndsWith(".nii.gz", StringComparison.OrdinalIgnoreCase) => DetectedFormat.TarArchive,
            ".7z" => DetectedFormat.SevenZip,
            ".dcm" => DetectedFormat.Dicom,
            ".nii" => DetectedFormat.Nifti,
            ".gz" when path.EndsWith(".nii.gz", StringComparison.OrdinalIgnoreCase) => DetectedFormat.Nifti,
            ".fasta" or ".fa" or ".fna" => DetectedFormat.Fasta,
            ".fastq" or ".fq" => DetectedFormat.Fastq,
            ".vcf" => DetectedFormat.Vcf,
            ".bed" => DetectedFormat.Bed,
            ".gff" or ".gff3" or ".gtf" => DetectedFormat.Gff,
            ".gguf" => DetectedFormat.Gguf,
            ".qasm" => DetectedFormat.Qasm,
            ".pdb" or ".ent" => DetectedFormat.Pdb,
            ".xlsx" => DetectedFormat.Xlsx,
            _ => LooksLikeTfRecord(h) ? DetectedFormat.TfRecord : DetectedFormat.UnknownBinary
        };
    }

    private static DetectedFormat DetectFolder(string dir)
    {
        if (File.Exists(Path.Combine(dir, "chroma.sqlite3")))
            return DetectedFormat.ChromaFolder;
        if (Directory.Exists(Path.Combine(dir, "_versions")) || Directory.GetFiles(dir, "*.lance", SearchOption.AllDirectories).Length > 0)
            return DetectedFormat.LanceFolder;
        if (Directory.GetFiles(dir, "*.sqlite*", SearchOption.TopDirectoryOnly).Length > 0 ||
            File.Exists(Path.Combine(dir, "collection.json")) ||
            Directory.Exists(Path.Combine(dir, "collections")))
            return DetectedFormat.QdrantFolder;
        return DetectedFormat.UnknownBinary;
    }

    private static bool CheckSafetensorsHeader(ReadOnlySpan<byte> h, long fileLen)
    {
        if (h.Length < 10) return false;
        ulong headerLen = BinaryPrimitives.ReadUInt64LittleEndian(h[..8]);
        return headerLen > 2 && headerLen < 100_000_000 && (long)(headerLen + 8) <= fileLen && h[8] == (byte)'{';
    }

    private static bool LooksLikeTfRecord(ReadOnlySpan<byte> h)
    {
        if (h.Length < 12) return false;
        ulong len = BinaryPrimitives.ReadUInt64LittleEndian(h[..8]);
        uint crc = BinaryPrimitives.ReadUInt32LittleEndian(h.Slice(8, 4));
        return len < 256_000_000 && Crc32C.ComputeMasked(h[..8]) == crc;
    }

    private static bool LooksLikeHnswlib(ReadOnlySpan<byte> h, long fileLen)
    {
        if (h.Length < 32) return false;
        ulong maxElements = BinaryPrimitives.ReadUInt64LittleEndian(h.Slice(8, 8));
        ulong curCount = BinaryPrimitives.ReadUInt64LittleEndian(h.Slice(16, 8));
        return maxElements > 0 && maxElements < 1_000_000_000 && curCount <= maxElements && fileLen >= 64;
    }

    private static bool IsNpzArchive(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            return zip.Entries.Any(e => e.Name.EndsWith(".npy", StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    private static bool IsSparseNpz(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var names = zip.Entries.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return names.Contains("format.npy") && names.Contains("shape.npy") && names.Contains("data.npy") &&
                   ((names.Contains("indices.npy") && names.Contains("indptr.npy")) ||
                    (names.Contains("row.npy") && names.Contains("col.npy")));
        }
        catch { return false; }
    }
}
