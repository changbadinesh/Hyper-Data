using System.Buffers;
using System.IO.MemoryMappedFiles;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DataViewer.Core.Memory;

public delegate void SpanAction(ReadOnlySpan<byte> span);
public delegate TResult SpanFunc<out TResult>(ReadOnlySpan<byte> span);

/// <summary>
/// Low-level, zero-copy memory-mapped file wrapper that maps only requested
/// byte windows on demand so multi-gigabyte files can be inspected section-wise
/// without exhausting RAM or hanging the UI.
/// </summary>
public sealed unsafe class MappedFileWindow : IDisposable
{
    private readonly FileStream _fs;
    private readonly MemoryMappedFile? _mmf;
    private bool _disposed;

    public string FilePath { get; }
    public long Length { get; }

    public MappedFileWindow(string filePath)
    {
        FilePath = filePath;
        _fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 4096,
            FileOptions.RandomAccess);
        Length = _fs.Length;

        if (Length > 0)
        {
            _mmf = MemoryMappedFile.CreateFromFile(
                _fs,
                mapName: null,
                capacity: 0,
                MemoryMappedFileAccess.Read,
                HandleInheritability.None,
                leaveOpen: true);
        }
    }

    /// <summary>
    /// Reads a window of bytes into a caller-provided span using zero-copy mapped memory.
    /// Returns the actual number of bytes read.
    /// </summary>
    public int ReadBytes(long offset, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_mmf is null || offset < 0 || offset >= Length || destination.IsEmpty)
            return 0;

        long available = Length - offset;
        int toRead = (int)Math.Min(destination.Length, available);

        using var accessor = _mmf.CreateViewAccessor(offset, toRead, MemoryMappedFileAccess.Read);
        byte* ptr = null;
        accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
        try
        {
            long viewOffset = accessor.PointerOffset;
            var src = new ReadOnlySpan<byte>(ptr + viewOffset, toRead);
            src.CopyTo(destination);
        }
        finally
        {
            accessor.SafeMemoryMappedViewHandle.ReleasePointer();
        }
        return toRead;
    }

    /// <summary>
    /// Executes a zero-copy callback over a mapped byte window without allocating a buffer.
    /// </summary>
    public TResult WithMappedSpan<TResult>(long offset, int length, SpanFunc<TResult> action)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_mmf is null || offset < 0 || offset >= Length || length <= 0)
            return action(ReadOnlySpan<byte>.Empty);

        int toMap = (int)Math.Min(length, Length - offset);
        using var accessor = _mmf.CreateViewAccessor(offset, toMap, MemoryMappedFileAccess.Read);
        byte* ptr = null;
        accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
        try
        {
            var span = new ReadOnlySpan<byte>(ptr + accessor.PointerOffset, toMap);
            return action(span);
        }
        finally
        {
            accessor.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    /// <summary>
    /// Executes an action over a mapped byte window without allocating.
    /// </summary>
    public void WithMappedSpan(long offset, int length, SpanAction action)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_mmf is null || offset < 0 || offset >= Length || length <= 0)
        {
            action(ReadOnlySpan<byte>.Empty);
            return;
        }

        int toMap = (int)Math.Min(length, Length - offset);
        using var accessor = _mmf.CreateViewAccessor(offset, toMap, MemoryMappedFileAccess.Read);
        byte* ptr = null;
        accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
        try
        {
            var span = new ReadOnlySpan<byte>(ptr + accessor.PointerOffset, toMap);
            action(span);
        }
        finally
        {
            accessor.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    /// <summary>
    /// Computes min, max, and mean over a float32 span using hardware SIMD (Vector&lt;float&gt;).
    /// </summary>
    public static (float Min, float Max, double Mean) ComputeStatsF32(ReadOnlySpan<float> data)
    {
        if (data.IsEmpty) return (0, 0, 0);

        float min = float.PositiveInfinity;
        float max = float.NegativeInfinity;
        double sum = 0;

        int i = 0;
        if (Vector.IsHardwareAccelerated && data.Length >= Vector<float>.Count * 2)
        {
            var vMin = new Vector<float>(float.PositiveInfinity);
            var vMax = new Vector<float>(float.NegativeInfinity);
            var vSum = Vector<float>.Zero;

            int simdLen = data.Length - (data.Length % Vector<float>.Count);
            for (; i < simdLen; i += Vector<float>.Count)
            {
                var v = new Vector<float>(data.Slice(i, Vector<float>.Count));
                vMin = Vector.Min(vMin, v);
                vMax = Vector.Max(vMax, v);
                vSum += v;
            }

            for (int k = 0; k < Vector<float>.Count; k++)
            {
                if (vMin[k] < min) min = vMin[k];
                if (vMax[k] > max) max = vMax[k];
                sum += vSum[k];
            }
        }

        for (; i < data.Length; i++)
        {
            float val = data[i];
            if (float.IsNaN(val)) continue;
            if (val < min) min = val;
            if (val > max) max = val;
            sum += val;
        }

        return (min, max, sum / data.Length);
    }

    /// <summary>
    /// Computes L2 squared distance between two float32 vectors using SIMD.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float L2DistanceSquaredSimd(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int len = Math.Min(a.Length, b.Length);
        float sum = 0;
        int i = 0;
        if (Vector.IsHardwareAccelerated && len >= Vector<float>.Count)
        {
            var vSum = Vector<float>.Zero;
            int simdLen = len - (len % Vector<float>.Count);
            for (; i < simdLen; i += Vector<float>.Count)
            {
                var va = new Vector<float>(a.Slice(i, Vector<float>.Count));
                var vb = new Vector<float>(b.Slice(i, Vector<float>.Count));
                var diff = va - vb;
                vSum += diff * diff;
            }
            sum = Vector.Dot(vSum, Vector<float>.One);
        }
        for (; i < len; i++)
        {
            float d = a[i] - b[i];
            sum += d * d;
        }
        return sum;
    }

    /// <summary>
    /// Computes cosine similarity between two float32 vectors using SIMD.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float CosineSimilaritySimd(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int len = Math.Min(a.Length, b.Length);
        float dot = 0, normA = 0, normB = 0;
        int i = 0;
        if (Vector.IsHardwareAccelerated && len >= Vector<float>.Count)
        {
            var vDot = Vector<float>.Zero;
            var vNormA = Vector<float>.Zero;
            var vNormB = Vector<float>.Zero;
            int simdLen = len - (len % Vector<float>.Count);
            for (; i < simdLen; i += Vector<float>.Count)
            {
                var va = new Vector<float>(a.Slice(i, Vector<float>.Count));
                var vb = new Vector<float>(b.Slice(i, Vector<float>.Count));
                vDot += va * vb;
                vNormA += va * va;
                vNormB += vb * vb;
            }
            dot = Vector.Dot(vDot, Vector<float>.One);
            normA = Vector.Dot(vNormA, Vector<float>.One);
            normB = Vector.Dot(vNormB, Vector<float>.One);
        }
        for (; i < len; i++)
        {
            dot += a[i] * b[i];
            normA += a[i] * a[i];
            normB += b[i] * b[i];
        }
        float denom = MathF.Sqrt(normA) * MathF.Sqrt(normB);
        return denom > 1e-12f ? dot / denom : 0f;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _mmf?.Dispose();
        _fs.Dispose();
    }
}

/// <summary>
/// Castagnoli CRC32C (used by TFRecord masked CRCs) with hardware/table acceleration.
/// </summary>
public static class Crc32C
{
    private const uint Polynomial = 0x82F63B78u;
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint crc = i;
            for (int j = 0; j < 8; j++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ Polynomial : crc >> 1;
            t[i] = crc;
        }
        return t;
    }

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

    /// <summary>
    /// TFRecord masked CRC32C: ((crc &gt;&gt; 15) | (crc &lt;&lt; 17)) + 0xa282ead8
    /// </summary>
    public static uint Mask(uint crc) => ((crc >> 15) | (crc << 17)) + 0xa282ead8u;

    public static uint ComputeMasked(ReadOnlySpan<byte> data) => Mask(Compute(data));
}
