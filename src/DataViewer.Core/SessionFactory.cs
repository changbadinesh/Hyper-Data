using DataViewer.Core.Formats;
using DataViewer.Core.Formats.Archives;
using DataViewer.Core.Formats.Arrays;
using DataViewer.Core.Formats.Bio;
using DataViewer.Core.Formats.Columnar;
using DataViewer.Core.Formats.Media;
using DataViewer.Core.Formats.Medical;
using DataViewer.Core.Formats.Models;
using DataViewer.Core.Formats.Quantum;
using DataViewer.Core.Formats.Text;
using DataViewer.Core.Formats.Vectors;
using DataViewer.Core.Models;

namespace DataViewer.Core;

public static class SessionFactory
{
    public static IDataFileSession Open(string path)
    {
        var fmt = FormatDetector.Detect(path);
        return fmt switch
        {
            DetectedFormat.Npy => new NpyHandler(path),
            DetectedFormat.Npz => new NpzHandler(path, isSparse: false),
            DetectedFormat.SparseNpz => new NpzHandler(path, isSparse: true),
            DetectedFormat.Hdf5 => new Hdf5Handler(path),
            DetectedFormat.TfRecord => new TfRecordHandler(path),

            DetectedFormat.Sqlite => new SqliteHandler(path),
            DetectedFormat.MilvusLite => new SqliteHandler(path, "Milvus Lite DB (.db)"),
            DetectedFormat.Parquet => new ParquetHandler(path),
            DetectedFormat.ArrowOrFeather => new ArrowFeatherHandler(path),
            DetectedFormat.LanceFolder => new LanceHandler(path),

            DetectedFormat.Safetensors => new SafetensorsHandler(path),
            DetectedFormat.Onnx => new ProtobufGraphHandler(path, isOnnx: true),
            DetectedFormat.TensorFlowPb => new ProtobufGraphHandler(path, isOnnx: false),
            DetectedFormat.PyTorchCheckpoint => new PickleCheckpointHandler(path, "PyTorch Checkpoint (.pt/.pth)"),
            DetectedFormat.Pickle => new PickleCheckpointHandler(path, "Python Pickle (.pkl)"),
            DetectedFormat.Joblib => new PickleCheckpointHandler(path, "Joblib Pipeline (.joblib)"),
            DetectedFormat.GPickle => new PickleCheckpointHandler(path, "NetworkX Graph (.gpickle)"),

            DetectedFormat.Fvecs => new VecsHandler(path, VecsHandler.VecKind.Fvecs),
            DetectedFormat.Ivecs => new VecsHandler(path, VecsHandler.VecKind.Ivecs),
            DetectedFormat.Bvecs => new VecsHandler(path, VecsHandler.VecKind.Bvecs),
            DetectedFormat.FaissIndex or
            DetectedFormat.HnswlibBin or
            DetectedFormat.AnnoyIndex or
            DetectedFormat.ChromaFolder or
            DetectedFormat.QdrantFolder => new VectorIndexHandler(path, fmt),

            DetectedFormat.Kmb => new KickmixHandler(path, isKmx: false),
            DetectedFormat.Kmx => new KickmixHandler(path, isKmx: true),
            DetectedFormat.Qasm => new KickmixHandler(path, isKmx: false, isQasm: true),

            DetectedFormat.Dicom => new MedicalImagingHandler(path, MedicalImagingHandler.MedicalKind.Dicom),
            DetectedFormat.Nifti => new MedicalImagingHandler(path, MedicalImagingHandler.MedicalKind.Nifti),
            DetectedFormat.Fasta => new BioinformaticsHandler(path, BioinformaticsHandler.BioKind.Fasta),
            DetectedFormat.Fastq => new BioinformaticsHandler(path, BioinformaticsHandler.BioKind.Fastq),
            DetectedFormat.Vcf => new BioinformaticsHandler(path, BioinformaticsHandler.BioKind.Vcf),
            DetectedFormat.Bed => new BioinformaticsHandler(path, BioinformaticsHandler.BioKind.Bed),
            DetectedFormat.Gff => new BioinformaticsHandler(path, BioinformaticsHandler.BioKind.Gff),
            DetectedFormat.Pdb => new ProteinStructureHandler(path),
            DetectedFormat.Xlsx => new XlsxHandler(path),
            DetectedFormat.Gguf => new GgufHandler(path),

            DetectedFormat.PlainText => new PlainTextHandler(path, $"Plain Text / Config ({Path.GetExtension(path)})"),
            DetectedFormat.VecText => new PlainTextHandler(path, "Text Embeddings (.vec)", isVec: true),
            DetectedFormat.Csv => new DelimitedTableHandler(path, isTsv: false),
            DetectedFormat.Tsv => new DelimitedTableHandler(path, isTsv: true),
            DetectedFormat.Json => new StructuredTextHandler(path, StructuredTextHandler.Kind.Json, $"Structured JSON ({Path.GetExtension(path)})"),
            DetectedFormat.Jsonl => new StructuredTextHandler(path, StructuredTextHandler.Kind.Jsonl, $"Streaming JSONL ({Path.GetExtension(path)})"),
            DetectedFormat.Xml => new StructuredTextHandler(path, StructuredTextHandler.Kind.Xml, $"XML / Graph / Vector ({Path.GetExtension(path)})"),

            DetectedFormat.Png => new MediaAndGeoHandler(path, MediaAndGeoHandler.MediaKind.Png),
            DetectedFormat.Jpeg => new MediaAndGeoHandler(path, MediaAndGeoHandler.MediaKind.Jpeg),
            DetectedFormat.Wav => new MediaAndGeoHandler(path, MediaAndGeoHandler.MediaKind.Wav),
            DetectedFormat.Mp4 => new MediaAndGeoHandler(path, MediaAndGeoHandler.MediaKind.Mp4),
            DetectedFormat.GeoPackage => new SqliteHandler(path, "GeoPackage Spatial DB (.gpkg)"),
            DetectedFormat.Shapefile => new MediaAndGeoHandler(path, MediaAndGeoHandler.MediaKind.Shp),

            DetectedFormat.ZipArchive => new ArchiveHandler(path, ArchiveHandler.ArchiveKind.Zip),
            DetectedFormat.TarArchive => new ArchiveHandler(path, ArchiveHandler.ArchiveKind.Tar),
            DetectedFormat.SevenZip => new ArchiveHandler(path, ArchiveHandler.ArchiveKind.SevenZip),

            _ => new RawBinaryHandler(path)
        };
    }
}
