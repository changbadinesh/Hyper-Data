using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DataViewer.Core.Formats.Arrays;

public sealed record NpyHeader(
    int MajorVersion,
    int MinorVersion,
    string Descr,
    bool FortranOrder,
    long[] Shape,
    long DataOffset,
    int ElementByteSize)
{
    public long TotalElements => Shape.Length == 0 ? 1 : Shape.Aggregate(1L, (a, b) => a * b);
    public long RowCount => Shape.Length == 0 ? 1 : Shape[0];
    public long ColCount => Shape.Length <= 1 ? 1 : Shape.Skip(1).Aggregate(1L, (a, b) => a * b);
    public bool IsLittleEndian => !Descr.StartsWith('>');
}

/// <summary>
/// Low-level, zero-allocation NPY v1/v2/v3 parser and writer.
/// </summary>
public static partial class NpyCodec
{
    private static readonly byte[] Magic = { 0x93, (byte)'N', (byte)'U', (byte)'M', (byte)'P', (byte)'Y' };

    [GeneratedRegex(@"'descr'\s*:\s*'([^']+)'", RegexOptions.Compiled)]
    private static partial Regex DescrRegex();

    [GeneratedRegex(@"'fortran_order'\s*:\s*(True|False)", RegexOptions.Compiled)]
    private static partial Regex FortranRegex();

    [GeneratedRegex(@"'shape'\s*:\s*\(([^)]*)\)", RegexOptions.Compiled)]
    private static partial Regex ShapeRegex();

    public static NpyHeader ReadHeader(ReadOnlySpan<byte> prefix)
    {
        if (prefix.Length < 10 || !prefix[..6].SequenceEqual(Magic))
            throw new InvalidDataException("Invalid NPY magic bytes.");

        byte major = prefix[6];
        byte minor = prefix[7];
        int headerLen;
        int offsetToDict;

        if (major == 1)
        {
            headerLen = BinaryPrimitives.ReadUInt16LittleEndian(prefix.Slice(8, 2));
            offsetToDict = 10;
        }
        else if (major is 2 or 3)
        {
            headerLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(prefix.Slice(8, 4));
            offsetToDict = 12;
        }
        else
        {
            throw new NotSupportedException($"Unsupported NPY version {major}.{minor}");
        }

        if (prefix.Length < offsetToDict + headerLen)
            throw new InvalidDataException("NPY header truncated.");

        string dict = Encoding.UTF8.GetString(prefix.Slice(offsetToDict, headerLen)).Trim();
        var descrMatch = DescrRegex().Match(dict);
        var fortranMatch = FortranRegex().Match(dict);
        var shapeMatch = ShapeRegex().Match(dict);

        if (!descrMatch.Success || !shapeMatch.Success)
            throw new InvalidDataException($"Malformed NPY header dict: {dict}");

        string descr = descrMatch.Groups[1].Value;
        bool fortran = fortranMatch.Success && fortranMatch.Groups[1].Value == "True";
        string shapeStr = shapeMatch.Groups[1].Value.Trim();

        long[] shape = string.IsNullOrEmpty(shapeStr)
            ? Array.Empty<long>()
            : shapeStr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                      .Select(long.Parse)
                      .ToArray();

        int elemSize = GetElementByteSize(descr);
        return new NpyHeader(major, minor, descr, fortran, shape, offsetToDict + headerLen, elemSize);
    }

    public static NpyHeader ReadHeader(Stream stream)
    {
        Span<byte> pre = stackalloc byte[12];
        stream.ReadExactly(pre[..10]);
        if (!pre[..6].SequenceEqual(Magic))
            throw new InvalidDataException("Invalid NPY magic bytes.");
        byte major = pre[6];
        int headerLen;
        if (major == 1)
        {
            headerLen = BinaryPrimitives.ReadUInt16LittleEndian(pre.Slice(8, 2));
        }
        else
        {
            stream.ReadExactly(pre.Slice(10, 2));
            headerLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(pre.Slice(8, 4));
        }
        byte[] buf = new byte[(major == 1 ? 10 : 12) + headerLen];
        pre[..(major == 1 ? 10 : 12)].CopyTo(buf);
        stream.ReadExactly(buf.AsSpan(major == 1 ? 10 : 12, headerLen));
        return ReadHeader(buf);
    }

    public static int GetElementByteSize(string descr)
    {
        string core = descr.TrimStart('<', '>', '|', '=');
        if (core.Length < 2) return 1;
        char kind = core[0];
        if (!int.TryParse(core[1..], out int size)) return 1;
        return kind == 'U' ? size * 4 : size;
    }

    public static object? ReadElement(ReadOnlySpan<byte> bytes, string descr)
    {
        bool le = !descr.StartsWith('>');
        string core = descr.TrimStart('<', '>', '|', '=');
        if (core.Length < 2) return BitConverter.ToString(bytes.ToArray());

        char kind = core[0];
        int size = int.TryParse(core[1..], out int s) ? s : 1;

        return (kind, size) switch
        {
            ('f', 2) => (float)(le ? BinaryPrimitives.ReadHalfLittleEndian(bytes) : BinaryPrimitives.ReadHalfBigEndian(bytes)),
            ('f', 4) => le ? BinaryPrimitives.ReadSingleLittleEndian(bytes) : BinaryPrimitives.ReadSingleBigEndian(bytes),
            ('f', 8) => le ? BinaryPrimitives.ReadDoubleLittleEndian(bytes) : BinaryPrimitives.ReadDoubleBigEndian(bytes),
            ('i', 1) => (sbyte)bytes[0],
            ('i', 2) => le ? BinaryPrimitives.ReadInt16LittleEndian(bytes) : BinaryPrimitives.ReadInt16BigEndian(bytes),
            ('i', 4) => le ? BinaryPrimitives.ReadInt32LittleEndian(bytes) : BinaryPrimitives.ReadInt32BigEndian(bytes),
            ('i', 8) => le ? BinaryPrimitives.ReadInt64LittleEndian(bytes) : BinaryPrimitives.ReadInt64BigEndian(bytes),
            ('u', 1) => bytes[0],
            ('u', 2) => le ? BinaryPrimitives.ReadUInt16LittleEndian(bytes) : BinaryPrimitives.ReadUInt16BigEndian(bytes),
            ('u', 4) => le ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : BinaryPrimitives.ReadUInt32BigEndian(bytes),
            ('u', 8) => le ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : BinaryPrimitives.ReadUInt64BigEndian(bytes),
            ('b', 1) => bytes[0] != 0,
            ('S', _) => Encoding.ASCII.GetString(bytes).TrimEnd('\0'),
            ('U', _) => Encoding.UTF32.GetString(bytes).TrimEnd('\0'),
            _ => BitConverter.ToString(bytes.ToArray())
        };
    }

    public static void WriteElement(Span<byte> dest, string descr, object? value)
    {
        bool le = !descr.StartsWith('>');
        string core = descr.TrimStart('<', '>', '|', '=');
        char kind = core.Length > 0 ? core[0] : 'f';
        int size = core.Length > 1 && int.TryParse(core[1..], out int s) ? s : 4;
        string str = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "0";

        switch (kind, size)
        {
            case ('f', 2):
                var h = (Half)double.Parse(str, CultureInfo.InvariantCulture);
                if (le) BinaryPrimitives.WriteHalfLittleEndian(dest, h); else BinaryPrimitives.WriteHalfBigEndian(dest, h);
                break;
            case ('f', 4):
                float f4 = float.Parse(str, CultureInfo.InvariantCulture);
                if (le) BinaryPrimitives.WriteSingleLittleEndian(dest, f4); else BinaryPrimitives.WriteSingleBigEndian(dest, f4);
                break;
            case ('f', 8):
                double f8 = double.Parse(str, CultureInfo.InvariantCulture);
                if (le) BinaryPrimitives.WriteDoubleLittleEndian(dest, f8); else BinaryPrimitives.WriteDoubleBigEndian(dest, f8);
                break;
            case ('i', 1):
                dest[0] = (byte)sbyte.Parse(str, CultureInfo.InvariantCulture);
                break;
            case ('i', 2):
                short i2 = short.Parse(str, CultureInfo.InvariantCulture);
                if (le) BinaryPrimitives.WriteInt16LittleEndian(dest, i2); else BinaryPrimitives.WriteInt16BigEndian(dest, i2);
                break;
            case ('i', 4):
                int i4 = int.Parse(str, CultureInfo.InvariantCulture);
                if (le) BinaryPrimitives.WriteInt32LittleEndian(dest, i4); else BinaryPrimitives.WriteInt32BigEndian(dest, i4);
                break;
            case ('i', 8):
                long i8 = long.Parse(str, CultureInfo.InvariantCulture);
                if (le) BinaryPrimitives.WriteInt64LittleEndian(dest, i8); else BinaryPrimitives.WriteInt64BigEndian(dest, i8);
                break;
            case ('u', 1):
                dest[0] = byte.Parse(str, CultureInfo.InvariantCulture);
                break;
            case ('u', 2):
                ushort u2 = ushort.Parse(str, CultureInfo.InvariantCulture);
                if (le) BinaryPrimitives.WriteUInt16LittleEndian(dest, u2); else BinaryPrimitives.WriteUInt16BigEndian(dest, u2);
                break;
            case ('u', 4):
                uint u4 = uint.Parse(str, CultureInfo.InvariantCulture);
                if (le) BinaryPrimitives.WriteUInt32LittleEndian(dest, u4); else BinaryPrimitives.WriteUInt32BigEndian(dest, u4);
                break;
            case ('u', 8):
                ulong u8 = ulong.Parse(str, CultureInfo.InvariantCulture);
                if (le) BinaryPrimitives.WriteUInt64LittleEndian(dest, u8); else BinaryPrimitives.WriteUInt64BigEndian(dest, u8);
                break;
            case ('b', 1):
                dest[0] = (str.Equals("true", StringComparison.OrdinalIgnoreCase) || str == "1") ? (byte)1 : (byte)0;
                break;
            case ('S', _):
                dest.Clear();
                Encoding.ASCII.GetBytes(str).AsSpan(0, Math.Min(str.Length, dest.Length)).CopyTo(dest);
                break;
        }
    }

    public static byte[] BuildHeaderBytes(NpyHeader header)
    {
        string shapePart = header.Shape.Length switch
        {
            0 => "()",
            1 => $"({header.Shape[0]},)",
            _ => "(" + string.Join(", ", header.Shape) + ")"
        };
        string dict = $"{{'descr': '{header.Descr}', 'fortran_order': {(header.FortranOrder ? "True" : "False")}, 'shape': {shapePart}, }}";
        byte[] dictBytes = Encoding.UTF8.GetBytes(dict);
        int preamble = header.MajorVersion == 1 ? 10 : 12;
        int totalUnpadded = preamble + dictBytes.Length + 1; // +1 for \n
        int pad = (64 - (totalUnpadded % 64)) % 64;
        int headerLen = dictBytes.Length + pad + 1;

        if (header.MajorVersion == 1 && headerLen > ushort.MaxValue)
        {
            preamble = 12;
            totalUnpadded = preamble + dictBytes.Length + 1;
            pad = (64 - (totalUnpadded % 64)) % 64;
            headerLen = dictBytes.Length + pad + 1;
        }

        byte[] result = new byte[preamble + headerLen];
        Magic.CopyTo(result, 0);
        result[6] = (byte)(preamble == 10 ? 1 : 2);
        result[7] = 0;
        if (preamble == 10)
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(8, 2), (ushort)headerLen);
        else
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8, 4), (uint)headerLen);

        dictBytes.CopyTo(result, preamble);
        for (int i = 0; i < pad; i++)
            result[preamble + dictBytes.Length + i] = (byte)' ';
        result[^1] = (byte)'\n';
        return result;
    }
}
