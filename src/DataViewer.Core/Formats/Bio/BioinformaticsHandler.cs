using System.Diagnostics;
using System.Text;
using DataViewer.Core.Memory;
using DataViewer.Core.Models;

namespace DataViewer.Core.Formats.Bio;

/// <summary>
/// Section-wise memory-mapped DNA / Bioinformatics &amp; DNA AI handler:
/// - FASTA (.fasta / .fa / .fna): Sequence ID, length, GC%, sequence preview.
/// - FASTQ (.fastq / .fq): Read ID, sequence, length, mean Phred quality score, GC%.
/// - VCF (.vcf), BED (.bed), GFF/GTF (.gff/.gff3/.gtf): Tabular genomic intervals &amp; variants.
/// </summary>
public sealed class BioinformaticsHandler : IDataFileSession
{
    public enum BioKind { Fasta, Fastq, Vcf, Bed, Gff }

    private readonly MappedFileWindow _mapped;
    private readonly BioKind _kind;
    private readonly List<(long Offset, long EndOffset)> _records = new();

    public FileSummary Summary { get; }
    public bool HasUnsavedChanges => false;

    public BioinformaticsHandler(string path, BioKind kind)
    {
        var sw = Stopwatch.StartNew();
        _mapped = new MappedFileWindow(path);
        _kind = kind;
        IndexRecords();
        sw.Stop();

        Summary = new FileSummary(
            Path: path,
            FormatName: kind switch
            {
                BioKind.Fasta => "FASTA Sequences (.fasta/.fa)",
                BioKind.Fastq => "FASTQ Sequencing Reads (.fastq/.fq)",
                BioKind.Vcf => "VCF Variant Call Format (.vcf)",
                BioKind.Bed => "BED Genomic Intervals (.bed)",
                BioKind.Gff => "GFF/GTF Gene Annotations (.gff/.gtf)",
                _ => "Bioinformatics"
            },
            Category: DataCategory.ArraysAndTensors,
            PreferredLayout: ViewLayoutKind.TabularGrid,
            FileSizeBytes: _mapped.Length,
            ParseTimeMs: sw.Elapsed.TotalMilliseconds,
            IsReadOnly: true,
            SummaryText: $"Records: {_records.Count:N0} | Size: {_mapped.Length:N0} B"
        );
    }

    private void IndexRecords()
    {
        if (_mapped.Length == 0) return;
        var lineStarts = new List<long> { 0 };
        byte[] buf = new byte[1024 * 1024];
        long pos = 0;
        while (pos < _mapped.Length)
        {
            int read = _mapped.ReadBytes(pos, buf);
            if (read == 0) break;
            var span = buf.AsSpan(0, read);
            int idx = 0;
            while (true)
            {
                int nl = span[idx..].IndexOf((byte)'\n');
                if (nl < 0) break;
                long next = pos + idx + nl + 1;
                if (next < _mapped.Length) lineStarts.Add(next);
                idx += nl + 1;
            }
            pos += read;
        }

        if (_kind == BioKind.Fasta)
        {
            long curStart = -1;
            byte[] firstChar = new byte[1];
            foreach (long ls in lineStarts)
            {
                _mapped.ReadBytes(ls, firstChar);
                if (firstChar[0] == (byte)'>')
                {
                    if (curStart >= 0) _records.Add((curStart, ls));
                    curStart = ls;
                }
            }
            if (curStart >= 0) _records.Add((curStart, _mapped.Length));
        }
        else if (_kind == BioKind.Fastq)
        {
            for (int i = 0; i + 3 < lineStarts.Count; i += 4)
            {
                long end = i + 4 < lineStarts.Count ? lineStarts[i + 4] : _mapped.Length;
                _records.Add((lineStarts[i], end));
            }
        }
        else
        {
            byte[] firstChar = new byte[1];
            for (int i = 0; i < lineStarts.Count; i++)
            {
                _mapped.ReadBytes(lineStarts[i], firstChar);
                if (firstChar[0] == (byte)'#') continue;
                long end = i + 1 < lineStarts.Count ? lineStarts[i + 1] : _mapped.Length;
                _records.Add((lineStarts[i], end));
            }
        }
    }

    public Task<IReadOnlyList<DataEntryInfo>> GetEntriesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DataEntryInfo>>(new[]
        {
            new DataEntryInfo("bio", Path.GetFileName(_mapped.FilePath), _kind.ToString(), _records.Count, _mapped.Length)
        });

    public Task<TabularPage> ReadPageAsync(string entryId, long startRow, int rowCount, CancellationToken ct = default)
    {
        var cols = _kind switch
        {
            BioKind.Fasta => new List<ColumnSchema> { new("#", "int64", false), new("Sequence ID", "string", false), new("Length (bp)", "int64", false), new("GC %", "float64", false), new("Sequence Preview", "string", false) },
            BioKind.Fastq => new List<ColumnSchema> { new("#", "int64", false), new("Read ID", "string", false), new("Length", "int64", false), new("Mean Phred", "float64", false), new("GC %", "float64", false), new("Sequence", "string", false) },
            BioKind.Vcf => new List<ColumnSchema> { new("#", "int64", false), new("CHROM", "string", false), new("POS", "string", false), new("ID", "string", false), new("REF", "string", false), new("ALT", "string", false), new("QUAL", "string", false), new("FILTER", "string", false) },
            BioKind.Bed => new List<ColumnSchema> { new("#", "int64", false), new("chrom", "string", false), new("chromStart", "string", false), new("chromEnd", "string", false), new("name", "string", false), new("score", "string", false) },
            _ => new List<ColumnSchema> { new("#", "int64", false), new("seqid", "string", false), new("source", "string", false), new("type", "string", false), new("start", "string", false), new("end", "string", false), new("attributes", "string", false) }
        };

        int actual = (int)Math.Max(0, Math.Min(rowCount, _records.Count - startRow));
        var rows = new List<object?[]>(actual);

        for (int i = 0; i < actual; i++)
        {
            ct.ThrowIfCancellationRequested();
            long idx = startRow + i;
            var (s, e) = _records[(int)idx];
            int len = (int)Math.Min(e - s, 65536);
            byte[] buf = new byte[len];
            _mapped.ReadBytes(s, buf);
            string text = Encoding.UTF8.GetString(buf).TrimEnd('\r', '\n');

            if (_kind == BioKind.Fasta)
            {
                var lines = text.Split('\n');
                string id = lines[0].TrimStart('>').Trim();
                string seq = string.Concat(lines.Skip(1).Select(l => l.Trim()));
                double gc = ComputeGc(seq);
                rows.Add(new object?[] { idx + 1, id, seq.Length, gc.ToString("F1"), seq.Length > 80 ? seq[..80] + "..." : seq });
            }
            else if (_kind == BioKind.Fastq)
            {
                var lines = text.Split('\n');
                string id = lines.Length > 0 ? lines[0].TrimStart('@').Trim() : "";
                string seq = lines.Length > 1 ? lines[1].Trim() : "";
                string qual = lines.Length > 3 ? lines[3].Trim() : "";
                double meanQ = qual.Length > 0 ? qual.Average(c => c - 33) : 0;
                rows.Add(new object?[] { idx + 1, id, seq.Length, meanQ.ToString("F1"), ComputeGc(seq).ToString("F1"), seq.Length > 80 ? seq[..80] + "..." : seq });
            }
            else
            {
                var parts = text.Split('\t');
                var row = new object?[cols.Count];
                row[0] = idx + 1;
                for (int c = 1; c < cols.Count; c++)
                    row[c] = c - 1 < parts.Length ? parts[c - 1] : "";
                rows.Add(row);
            }
        }

        return Task.FromResult(new TabularPage { TotalRows = _records.Count, StartRow = startRow, Columns = cols, Rows = rows });
    }

    private static double ComputeGc(string seq)
    {
        if (seq.Length == 0) return 0;
        int gc = 0;
        foreach (char c in seq)
            if (c is 'G' or 'C' or 'g' or 'c') gc++;
        return 100.0 * gc / seq.Length;
    }

    public Task<IReadOnlyList<TreeNodeItem>> ReadTreeAsync(string entryId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<TreeNodeItem>>(new[]
        {
            new TreeNodeItem { Key = "Format", Value = _kind.ToString(), TypeName = "Bio" },
            new TreeNodeItem { Key = "RecordCount", Value = _records.Count.ToString("N0"), TypeName = "int64" }
        });

    public Task ApplyEditAsync(CellEdit edit, CancellationToken ct = default) => Task.CompletedTask;
    public Task<TabularPage> ExecuteQueryAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<VectorSearchHit>> SearchVectorsAsync(string entryId, float[] queryVector, int topK, bool cosine = true, CancellationToken ct = default) => throw new NotSupportedException();
    public Task SaveAsync(string? targetPath = null, CancellationToken ct = default) => Task.CompletedTask;
    public void Dispose() => _mapped.Dispose();
}
