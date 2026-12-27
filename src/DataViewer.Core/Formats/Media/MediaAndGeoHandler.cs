using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using DataViewer.Core.Memory;
using DataViewer.Core.Models;

namespace DataViewer.Core.Formats.Media;

/// <summary>
/// Native zero-copy binary parser for Images (.png/.jpg), Audio (.wav with PCM sample paging),
/// Video (.mp4 ISO BMFF atom tree), and Geo Shapefiles (.shp).
/// </summary>
public sealed class MediaAndGeoHandler : IDataFileSession
{
    public enum MediaKind { Png, Jpeg, Wav, Mp4, Shp }

    private readonly MappedFileWindow _mapped;
    private readonly MediaKind _kind;
    private readonly List<TreeNodeItem> _props = new();
    private readonly List<(string Name, long Offset, long Size, string Info)> _items = new();
    private long _wavDataOffset;
    private long _wavDataSize;
    private int _wavChannels = 1;
    private int _wavBitsPerSample = 16;

    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => false;

    public MediaAndGeoHandler(string path, MediaKind kind)
    {
        var sw = Stopwatch.StartNew();
        _mapped = new MappedFileWindow(path);
        _kind = kind;

        switch (kind)
        {
            case MediaKind.Png: ParsePng(); break;
            case MediaKind.Jpeg: ParseJpeg(); break;
            case MediaKind.Wav: ParseWav(); break;
            case MediaKind.Mp4: ParseMp4(); break;
            case MediaKind.Shp: ParseShp(); break;
        }

        sw.Stop();
        Summary = new FileSummary(
            Path: path,
            FormatName: kind switch
            {
                MediaKind.Png => "PNG Image (.png)",
                MediaKind.Jpeg => "JPEG Image (.jpg)",
                MediaKind.Wav => "WAV Audio (.wav)",
                MediaKind.Mp4 => "MP4 Video (.mp4)",
                MediaKind.Shp => "ESRI Shapefile (.shp)",
                _ => "Media"
            },
            Category: DataCategory.RawBinary,
            PreferredLayout: ViewLayoutKind.TabularGrid,
            FileSizeBytes: _mapped.Length,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: true,
            SummaryText: string.Join(" | ", _props.Take(4).Select(p => $"{p.Key}: {p.Value}"))
        );
    }

    private void ParsePng()
    {
        Span<byte> ihdr = stackalloc byte[32];
        if (_mapped.ReadBytes(0, ihdr) >= 26)
        {
            uint w = BinaryPrimitives.ReadUInt32BigEndian(ihdr.Slice(16, 4));
            uint h = BinaryPrimitives.ReadUInt32BigEndian(ihdr.Slice(20, 4));
            byte bitDepth = ihdr[24];
            byte colorType = ihdr[25];
            _props.Add(new TreeNodeItem { Key = "Width", Value = w.ToString(), TypeName = "px" });
            _props.Add(new TreeNodeItem { Key = "Height", Value = h.ToString(), TypeName = "px" });
            _props.Add(new TreeNodeItem { Key = "BitDepth", Value = bitDepth.ToString(), TypeName = "bits" });
            _props.Add(new TreeNodeItem { Key = "ColorType", Value = colorType.ToString(), TypeName = "enum" });
        }
        long pos = 8;
        Span<byte> ch = stackalloc byte[8];
        while (pos + 12 <= _mapped.Length && _items.Count < 2000)
        {
            if (_mapped.ReadBytes(pos, ch) < 8) break;
            uint len = BinaryPrimitives.ReadUInt32BigEndian(ch[..4]);
            string tag = Encoding.ASCII.GetString(ch.Slice(4, 4));
            _items.Add((tag, pos, len, "PNG Chunk"));
            pos += 12 + len;
        }
    }

    private void ParseJpeg()
    {
        _props.Add(new TreeNodeItem { Key = "FileSize", Value = $"{_mapped.Length:N0} B", TypeName = "bytes" });
        long pos = 2;
        Span<byte> buf = stackalloc byte[16];
        while (pos + 4 <= _mapped.Length && _items.Count < 2000)
        {
            if (_mapped.ReadBytes(pos, buf[..4]) < 4) break;
            if (buf[0] != 0xFF) break;
            byte marker = buf[1];
            if (marker == 0xD9 || marker == 0xDA)
            {
                _items.Add(($"0xFF{marker:X2}", pos, _mapped.Length - pos, marker == 0xDA ? "SOS (Scan Data)" : "EOI"));
                break;
            }
            ushort segLen = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(2, 2));
            if (marker is 0xC0 or 0xC2 && _mapped.ReadBytes(pos, buf[..9]) >= 9)
            {
                ushort h = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(5, 2));
                ushort w = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(7, 2));
                _props.Add(new TreeNodeItem { Key = "Width", Value = w.ToString(), TypeName = "px" });
                _props.Add(new TreeNodeItem { Key = "Height", Value = h.ToString(), TypeName = "px" });
            }
            _items.Add(($"0xFF{marker:X2}", pos, segLen + 2, "JPEG Segment"));
            pos += 2 + segLen;
        }
    }

    private void ParseWav()
    {
        long pos = 12;
        Span<byte> hdr = stackalloc byte[24];
        while (pos + 8 <= _mapped.Length)
        {
            if (_mapped.ReadBytes(pos, hdr[..8]) < 8) break;
            string id = Encoding.ASCII.GetString(hdr[..4]);
            uint sz = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(4, 4));
            if (id == "fmt " && sz >= 16 && _mapped.ReadBytes(pos + 8, hdr[..16]) >= 16)
            {
                _wavChannels = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(2, 2));
                uint sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(4, 4));
                _wavBitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(14, 2));
                _props.Add(new TreeNodeItem { Key = "Channels", Value = _wavChannels.ToString(), TypeName = "int" });
                _props.Add(new TreeNodeItem { Key = "SampleRate", Value = $"{sampleRate} Hz", TypeName = "Hz" });
                _props.Add(new TreeNodeItem { Key = "BitsPerSample", Value = _wavBitsPerSample.ToString(), TypeName = "bits" });
            }
            else if (id == "data")
            {
                _wavDataOffset = pos + 8;
                _wavDataSize = sz;
                _props.Add(new TreeNodeItem { Key = "DataBytes", Value = sz.ToString("N0"), TypeName = "bytes" });
            }
            _items.Add((id, pos, sz, "RIFF Chunk"));
            pos += 8 + sz + (sz % 2);
        }
    }

    private void ParseMp4()
    {
        long pos = 0;
        Span<byte> hdr = stackalloc byte[16];
        while (pos + 8 <= _mapped.Length && _items.Count < 2000)
        {
            if (_mapped.ReadBytes(pos, hdr[..8]) < 8) break;
            long size = BinaryPrimitives.ReadUInt32BigEndian(hdr[..4]);
            string box = Encoding.ASCII.GetString(hdr.Slice(4, 4));
            if (size == 1 && _mapped.ReadBytes(pos + 8, hdr.Slice(8, 8)) == 8)
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(hdr.Slice(8, 8));
            if (size < 8) break;
            _items.Add((box, pos, size, "MP4 Atom/Box"));
            _props.Add(new TreeNodeItem { Key = box, Value = $"{size:N0} B @ 0x{pos:X}", TypeName = "Box" });
            pos += size;
        }
    }

    private void ParseShp()
    {
        Span<byte> hdr = stackalloc byte[100];
        if (_mapped.ReadBytes(0, hdr) < 100) return;
        int shapeType = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(32, 4));
        double xmin = BinaryPrimitives.ReadDoubleLittleEndian(hdr.Slice(36, 8));
        double ymin = BinaryPrimitives.ReadDoubleLittleEndian(hdr.Slice(44, 8));
        double xmax = BinaryPrimitives.ReadDoubleLittleEndian(hdr.Slice(52, 8));
        double ymax = BinaryPrimitives.ReadDoubleLittleEndian(hdr.Slice(60, 8));

        _props.Add(new TreeNodeItem { Key = "ShapeType", Value = shapeType.ToString(), TypeName = "int32" });
        _props.Add(new TreeNodeItem { Key = "BBox", Value = $"[{xmin:G5}, {ymin:G5}, {xmax:G5}, {ymax:G5}]", TypeName = "bounds" });

        long pos = 100;
        Span<byte> rec = stackalloc byte[8];
        while (pos + 8 <= _mapped.Length && _items.Count < 100_000)
        {
            if (_mapped.ReadBytes(pos, rec) < 8) break;
            int recNum = BinaryPrimitives.ReadInt32BigEndian(rec[..4]);
            int contentWords = BinaryPrimitives.ReadInt32BigEndian(rec.Slice(4, 4));
            long byteLen = contentWords * 2L;
            _items.Add(($"Record #{recNum}", pos, byteLen, "SHP Geometry"));
            pos += 8 + byteLen;
        }
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
    {
        var list = new List<DataEntryInfo>
        {
            new("structure", _kind == MediaKind.Wav ? "RIFF Chunks" : "Container / Records", _kind.ToString(), _items.Count, _mapped.Length)
        };
        if (_kind == MediaKind.Wav && _wavDataSize > 0)
        {
            long frameCount = _wavDataSize / Math.Max(1, _wavChannels * (_wavBitsPerSample / 8));
            list.Add(new DataEntryInfo("pcm", "PCM Audio Samples", $"{_wavBitsPerSample}-bit", frameCount, _wavDataSize));
        }
        return Task.FromResult<IReadOnlyList<DataEntryInfo>>(list);
    }

    public Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        if (entryId == "pcm" && _kind == MediaKind.Wav && _wavDataSize > 0)
        {
            int bytesPerSample = Math.Max(1, _wavBitsPerSample / 8);
            int frameBytes = _wavChannels * bytesPerSample;
            long totalFrames = _wavDataSize / frameBytes;
            int actual = (int)Math.Max(0, Math.Min(rowCount, totalFrames - startRow));

            var cols = new List<ColumnSchema> { new("Frame #", "int64", false) };
            for (int c = 0; c < _wavChannels; c++) cols.Add(new($"Ch{c}", "int32", false));

            var rows = new List<object?[]>(actual);
            byte[] buf = new byte[frameBytes];
            for (int i = 0; i < actual; i++)
            {
                long frameIdx = startRow + i;
                _mapped.ReadBytes(_wavDataOffset + frameIdx * frameBytes, buf);
                var row = new object?[cols.Count];
                row[0] = frameIdx;
                for (int c = 0; c < _wavChannels; c++)
                    row[c + 1] = bytesPerSample == 2 ? BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(c * 2, 2)) : buf[c];
                rows.Add(row);
            }
            return Task.FromResult(new TabularPage { TotalRows = totalFrames, StartRow = startRow, Columns = cols, Rows = rows });
        }

        var sCols = new List<ColumnSchema> { new("#", "int64", false), new("Name / Tag", "string", false), new("Offset", "string", false), new("Size (Bytes)", "int64", false), new("Type", "string", false) };
        int sActual = (int)Math.Max(0, Math.Min(rowCount, _items.Count - startRow));
        var sRows = new List<object?[]>(sActual);
        for (int i = 0; i < sActual; i++)
        {
            var it = _items[(int)startRow + i];
            sRows.Add(new object?[] { startRow + i, it.Name, $"0x{it.Offset:X}", it.Size, it.Info });
        }
        return Task.FromResult(new TabularPage { TotalRows = _items.Count, StartRow = startRow, Columns = sCols, Rows = sRows });
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<TreeNodeItem>>(_props);

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default) => Task.CompletedTask;
    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default) => throw new NotSupportedException();
    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default) => Task.CompletedTask;
    public void Dispose() => _mapped.Dispose();
}
