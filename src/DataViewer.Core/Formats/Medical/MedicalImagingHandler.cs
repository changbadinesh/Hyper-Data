using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using DataViewer.Core.Memory;
using DataViewer.Core.Models;

namespace DataViewer.Core.Formats.Medical;

/// <summary>
/// Native binary parser for Medical AI formats:
/// - DICOM (.dcm): Parses 128-byte preamble + DICM + explicit/implicit VR tags (Patient, Modality, Rows, Cols, PixelData).
/// - NIfTI-1 (.nii / .nii.gz): Parses 348-byte NIfTI header (dims, voxel pixdim, datatype, sform/qform).
/// </summary>
public sealed class MedicalImagingHandler : IDataFileSession
{
    public enum MedicalKind { Dicom, Nifti }

    private readonly string _path;
    private readonly MedicalKind _kind;
    private readonly List<TreeNodeItem> _props = new();
    private readonly List<(string Tag, string Name, string VR, long Length, string Value)> _records = new();

    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => false;

    public MedicalImagingHandler(string path, MedicalKind kind)
    {
        var sw = Stopwatch.StartNew();
        _path = path;
        _kind = kind;
        long size = new FileInfo(path).Length;

        if (kind == MedicalKind.Dicom) ParseDicom(path);
        else ParseNifti(path);

        sw.Stop();
        Summary = new FileSummary(
            Path: path,
            FormatName: kind == MedicalKind.Dicom ? "DICOM Medical Image (.dcm)" : "NIfTI-1 Neuroimaging Volume (.nii/.nii.gz)",
            Category: DataCategory.ArraysAndTensors,
            PreferredLayout: ViewLayoutKind.TabularGrid,
            FileSizeBytes: size,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: true,
            SummaryText: string.Join(" | ", _props.Take(4).Select(p => $"{p.Key}={p.Value}"))
        );
    }

    private void ParseDicom(string path)
    {
        using var mapped = new MappedFileWindow(path);
        Span<byte> buf = stackalloc byte[4096];
        int read = mapped.ReadBytes(0, buf);
        if (read < 132) return;

        int pos = (buf[128] == (byte)'D' && buf[129] == (byte)'I' && buf[130] == (byte)'C' && buf[131] == (byte)'M') ? 132 : 0;
        var data = buf[..read];

        while (pos + 8 <= data.Length && _records.Count < 200)
        {
            ushort group = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos, 2));
            ushort elem = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos + 2, 2));
            string vr = Encoding.ASCII.GetString(data.Slice(pos + 4, 2));
            bool explicitVr = char.IsUpper(vr[0]) && char.IsUpper(vr[1]);

            int headerLen = 8;
            uint valLen;
            if (explicitVr && vr is "OB" or "OW" or "OF" or "SQ" or "UT" or "UN")
            {
                if (pos + 12 > data.Length) break;
                valLen = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 8, 4));
                headerLen = 12;
            }
            else if (explicitVr)
            {
                valLen = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos + 6, 2));
            }
            else
            {
                vr = "UN";
                valLen = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 4, 4));
            }

            string tagHex = $"({group:X4},{elem:X4})";
            string tagName = MapDicomTag(group, elem);
            string valPreview = "";
            int take = (int)Math.Min(valLen, (uint)Math.Max(0, data.Length - (pos + headerLen)));
            if (take > 0 && take <= 256)
            {
                var vSpan = data.Slice(pos + headerLen, take);
                if (vr is "US" && take >= 2) valPreview = BinaryPrimitives.ReadUInt16LittleEndian(vSpan).ToString();
                else if (vr is "UL" && take >= 4) valPreview = BinaryPrimitives.ReadUInt32LittleEndian(vSpan).ToString();
                else valPreview = Encoding.ASCII.GetString(vSpan).TrimEnd('\0', ' ');
            }
            else if (valLen > 256)
            {
                valPreview = $"<{valLen:N0} bytes>";
            }

            _records.Add((tagHex, tagName, vr, valLen, valPreview));
            if (tagName is "Modality" or "Rows" or "Columns" or "PatientID")
                _props.Add(new TreeNodeItem { Key = tagName, Value = valPreview, TypeName = vr });

            if (valLen == 0xFFFFFFFF || pos + headerLen + valLen > data.Length) break;
            pos += headerLen + (int)valLen;
        }
    }

    private static string MapDicomTag(ushort g, ushort e) => (g, e) switch
    {
        (0x0002, 0x0010) => "TransferSyntaxUID",
        (0x0008, 0x0060) => "Modality",
        (0x0010, 0x0010) => "PatientName",
        (0x0010, 0x0020) => "PatientID",
        (0x0028, 0x0010) => "Rows",
        (0x0028, 0x0011) => "Columns",
        (0x0028, 0x0100) => "BitsAllocated",
        (0x7FE0, 0x0010) => "PixelData",
        _ => "DicomTag"
    };

    private void ParseNifti(string path)
    {
        byte[] hdr = new byte[348];
        using (var fs = File.OpenRead(path))
        {
            if (path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
            {
                using var gz = new GZipStream(fs, CompressionMode.Decompress);
                gz.ReadExactly(hdr);
            }
            else
            {
                fs.ReadExactly(hdr);
            }
        }

        int sizeofHdr = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(0, 4));
        short ndim = BinaryPrimitives.ReadInt16LittleEndian(hdr.AsSpan(40, 2));
        var dims = new List<short>();
        for (int i = 1; i <= Math.Clamp((int)ndim, 1, 7); i++)
            dims.Add(BinaryPrimitives.ReadInt16LittleEndian(hdr.AsSpan(40 + i * 2, 2)));

        short datatype = BinaryPrimitives.ReadInt16LittleEndian(hdr.AsSpan(70, 2));
        short bitpix = BinaryPrimitives.ReadInt16LittleEndian(hdr.AsSpan(72, 2));
        float dx = BinaryPrimitives.ReadSingleLittleEndian(hdr.AsSpan(80, 4));
        float dy = BinaryPrimitives.ReadSingleLittleEndian(hdr.AsSpan(84, 4));
        float dz = BinaryPrimitives.ReadSingleLittleEndian(hdr.AsSpan(88, 4));
        string magic = Encoding.ASCII.GetString(hdr.AsSpan(344, 4)).TrimEnd('\0');

        void Add(string k, string v, string t)
        {
            _props.Add(new TreeNodeItem { Key = k, Value = v, TypeName = t });
            _records.Add((k, k, t, 0, v));
        }

        Add("Magic", magic, "char[4]");
        Add("HeaderSize", sizeofHdr.ToString(), "int32");
        Add("Dimensions", $"[{string.Join(" x ", dims)}]", "int16[]");
        Add("VoxelSpacing", $"({dx:G4}, {dy:G4}, {dz:G4}) mm", "float32");
        Add("Datatype", $"{datatype} ({bitpix} bpp)", "int16");
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DataEntryInfo>>(new[]
        {
            new DataEntryInfo("medical", Path.GetFileName(_path), _kind.ToString(), _records.Count, new FileInfo(_path).Length)
        });

    public Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        var cols = new List<ColumnSchema>
        {
            new("#", "int64", false),
            new("Tag / Field", "string", false),
            new("Name", "string", false),
            new("VR / Type", "string", false),
            new("Length", "int64", false),
            new("Value", "string", false)
        };
        int actual = (int)Math.Max(0, Math.Min(rowCount, _records.Count - startRow));
        var rows = new List<object?[]>(actual);
        for (int i = 0; i < actual; i++)
        {
            var r = _records[(int)startRow + i];
            rows.Add(new object?[] { startRow + i, r.Tag, r.Name, r.VR, r.Length, r.Value });
        }
        return Task.FromResult(new TabularPage { TotalRows = _records.Count, StartRow = startRow, Columns = cols, Rows = rows });
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<TreeNodeItem>>(_props);

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default) => Task.CompletedTask;
    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default) => throw new NotSupportedException();
    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default) => Task.CompletedTask;
    public void Dispose() { }
}
