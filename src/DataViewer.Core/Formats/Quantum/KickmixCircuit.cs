using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace DataViewer.Core.Formats.Quantum;

public sealed class QuantumGateOp
{
    public int Index { get; set; }
    public byte Opcode { get; set; }
    public string GateName { get; set; } = string.Empty;
    public int Arity { get; set; }
    public int? Q0 { get; set; }
    public int? Q1 { get; set; }
    public int? Q2 { get; set; }
    public uint? Param0 { get; set; }
    public uint? Param1 { get; set; }
    public ulong? AngleLo { get; set; }
    public ulong? AngleHi { get; set; }
    public string? Annotation { get; set; }

    public string ToKmxLine()
    {
        if (!string.IsNullOrEmpty(Annotation))
            return $"# @{Annotation}";

        var sb = new StringBuilder(GateName);
        if (Q0.HasValue) sb.Append(" q").Append(Q0.Value);
        if (Q1.HasValue) sb.Append(" q").Append(Q1.Value);
        if (Q2.HasValue) sb.Append(" q").Append(Q2.Value);
        if (AngleHi.HasValue && AngleHi.Value != 0)
            sb.Append($" angle=0x{AngleHi.Value:X}");
        else if (Param0.HasValue && Param0.Value != 0)
            sb.Append($" p0={Param0.Value}");
        return sb.ToString();
    }

    public string ToQasmLine()
    {
        if (!string.IsNullOrEmpty(Annotation))
            return $"// @{Annotation}";

        string name = GateName.ToLowerInvariant();
        return name switch
        {
            "cx" or "cnot" when Q0.HasValue && Q1.HasValue => $"cx q[{Q0}],q[{Q1}];",
            "cz" when Q0.HasValue && Q1.HasValue => $"cz q[{Q0}],q[{Q1}];",
            "ccx" or "toffoli" when Q0.HasValue && Q1.HasValue && Q2.HasValue => $"ccx q[{Q0}],q[{Q1}],q[{Q2}];",
            "mx" or "mz" or "measure" when Q0.HasValue => $"measure q[{Q0}] -> c[{Q0}];",
            "reset" when Q0.HasValue => $"reset q[{Q0}];",
            _ when Q0.HasValue && Q1.HasValue && Q2.HasValue => $"{name} q[{Q0}],q[{Q1}],q[{Q2}];",
            _ when Q0.HasValue && Q1.HasValue => $"{name} q[{Q0}],q[{Q1}];",
            _ when Q0.HasValue => $"{name} q[{Q0}];",
            _ => $"// {GateName}"
        };
    }
}

/// <summary>
/// Full Kickmix (.kmb binary &amp; .kmx text) circuit model with exact SoA binary round-trip,
/// gate editing, qubit reconnection, and exporters (.kmx, .qasm, .json, .svg).
/// </summary>
public sealed class KickmixCircuit
{
    public byte[] MagicHash { get; set; } = new byte[16];
    public uint[] Flags { get; set; } = { 2, 260, 1, 1 };
    public int QubitCount { get; set; }
    public byte[] RawHeaderSuffix { get; set; } = Array.Empty<byte>();
    public List<QuantumGateOp> Ops { get; } = new();

    public static string MapOpcodeName(byte op, out int arity)
    {
        // Low nibble encodes operand/section class in Kickmix KMB
        int low = op & 0x0F;
        arity = low switch
        {
            3 => 1, // 1q parameterized rotation
            6 => 0, // annotation
            _ => op switch
            {
                0x12 or 0x32 or 0xF2 => 3,
                0x21 or 0x31 or 0x81 or 0x01 => 2,
                0x11 or 0x50 or 0xA0 or 0x20 or 0x10 or 0x90 or 0xD0 => 1,
                _ => 0
            }
        };

        return op switch
        {
            0x00 => "BARRIER",
            0x01 => "CSWAP_OR_2Q",
            0x10 => "RESET",
            0x11 => "H",
            0x12 => "CCX",
            0x13 => "PHASE",
            0x20 => "T",
            0x21 => "CX",
            0x31 => "CZ",
            0x32 => "CCZ",
            0x50 => "S",
            0x81 => "SWAP",
            0x90 => "Y",
            0xA0 => "MX",
            0xD0 => "MZ",
            0xF2 => "CCX_FB",
            0x06 => "ANNOTATION",
            _ => $"OP_0x{op:X2}"
        };
    }

    public static byte NameToOpcode(string name, out int arity)
    {
        switch (name.Trim().ToUpperInvariant())
        {
            case "BARRIER": arity = 0; return 0x00;
            case "RESET": arity = 1; return 0x10;
            case "H": arity = 1; return 0x11;
            case "CCX": case "TOFFOLI": arity = 3; return 0x12;
            case "PHASE": case "RZ": case "Z_EXP": arity = 1; return 0x13;
            case "T": arity = 1; return 0x20;
            case "CX": case "CNOT": arity = 2; return 0x21;
            case "CZ": arity = 2; return 0x31;
            case "CCZ": arity = 3; return 0x32;
            case "S": arity = 1; return 0x50;
            case "SWAP": arity = 2; return 0x81;
            case "Y": arity = 1; return 0x90;
            case "MX": case "MEASURE": arity = 1; return 0xA0;
            case "MZ": arity = 1; return 0xD0;
            case "CCX_FB": arity = 3; return 0xF2;
            case "ANNOTATION": arity = 0; return 0x06;
            default:
                if (name.StartsWith("OP_0x", StringComparison.OrdinalIgnoreCase) &&
                    byte.TryParse(name[5..], System.Globalization.NumberStyles.HexNumber, null, out byte b))
                {
                    MapOpcodeName(b, out arity);
                    return b;
                }
                arity = 1;
                return 0x11;
        }
    }

    public static KickmixCircuit ParseKmb(ReadOnlySpan<byte> data)
    {
        if (data.Length < 0xE9)
            throw new InvalidDataException("File is too small to be a valid .kmb circuit.");

        var circuit = new KickmixCircuit();
        data[..16].CopyTo(circuit.MagicHash);
        for (int i = 0; i < 4; i++)
            circuit.Flags[i] = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0x10 + i * 4, 4));

        ulong[] counts = new ulong[11];
        for (int i = 0; i < 11; i++)
            counts[i] = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(0x20 + i * 8, 8));

        circuit.QubitCount = (int)counts[10];
        circuit.RawHeaderSuffix = data.Slice(0x78, 0xE1 - 0x78).ToArray();

        int pos = 0xE1;
        ulong opLen = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(pos, 8));
        pos += 8;
        ReadOnlySpan<byte> opcodes = data.Slice(pos, (int)opLen);
        pos += (int)opLen;

        var sections = new Dictionary<ulong, ReadOnlyMemory<byte>>();
        byte[] allBytes = data.ToArray();
        while (pos + 16 <= allBytes.Length)
        {
            ulong tag = BinaryPrimitives.ReadUInt64LittleEndian(allBytes.AsSpan(pos, 8));
            ulong blen = BinaryPrimitives.ReadUInt64LittleEndian(allBytes.AsSpan(pos + 8, 8));
            pos += 16;
            if (pos + (int)blen > allBytes.Length) break;
            sections[tag] = allBytes.AsMemory(pos, (int)blen);
            pos += (int)blen;
        }

        uint[] ReadU32Array(ulong tag)
        {
            if (!sections.TryGetValue(tag, out var mem)) return System.Array.Empty<uint>();
            int n = mem.Length / 4;
            var arr = new uint[n];
            var sp = mem.Span;
            for (int i = 0; i < n; i++)
                arr[i] = BinaryPrimitives.ReadUInt32LittleEndian(sp.Slice(i * 4, 4));
            return arr;
        }

        uint[] q3_0 = ReadU32Array(2);
        uint[] q3_1 = ReadU32Array(3);
        uint[] q3_2 = ReadU32Array(4);
        uint[] q2_0 = ReadU32Array(5);
        uint[] q2_1 = ReadU32Array(6);
        uint[] q1_0 = ReadU32Array(7);
        uint[] p7 = ReadU32Array(8);
        uint[] p8 = ReadU32Array(9);

        // Sec 10: 16-byte angle pairs
        var angles = new List<(ulong Lo, ulong Hi)>();
        if (sections.TryGetValue(10, out var sec9))
        {
            var sp = sec9.Span;
            for (int i = 0; i + 16 <= sp.Length; i += 16)
                angles.Add((BinaryPrimitives.ReadUInt64LittleEndian(sp.Slice(i, 8)), BinaryPrimitives.ReadUInt64LittleEndian(sp.Slice(i + 8, 8))));
        }

        // Sec 11: annotations string table
        var annotations = new List<string>();
        if (sections.TryGetValue(11, out var sec10) && sec10.Length >= 8)
        {
            var sp = sec10.Span;
            ulong strCount = BinaryPrimitives.ReadUInt64LittleEndian(sp[..8]);
            int strBase = 8 + (int)strCount * 8;
            if (strBase <= sp.Length)
            {
                for (int i = 0; i < (int)strCount; i++)
                {
                    int off = (int)BinaryPrimitives.ReadUInt64LittleEndian(sp.Slice(8 + i * 8, 8));
                    int nextOff = (i + 1 < (int)strCount)
                        ? (int)BinaryPrimitives.ReadUInt64LittleEndian(sp.Slice(8 + (i + 1) * 8, 8))
                        : sp.Length - strBase;
                    int sStart = strBase + off;
                    int sLen = Math.Max(0, Math.Min(nextOff - off, sp.Length - sStart));
                    annotations.Add(Encoding.UTF8.GetString(sp.Slice(sStart, sLen)).TrimStart('@'));
                }
            }
        }

        int i3 = 0, i2 = 0, i1 = 0, i7 = 0, i9 = 0, i10 = 0;
        int maxQ = circuit.QubitCount;

        for (int idx = 0; idx < opcodes.Length; idx++)
        {
            byte op = opcodes[idx];
            string name = MapOpcodeName(op, out int arity);
            var gate = new QuantumGateOp
            {
                Index = idx,
                Opcode = op,
                GateName = name,
                Arity = arity
            };

            if (op == 0x06)
            {
                if (i10 < annotations.Count) gate.Annotation = annotations[i10++];
            }
            else if (op == 0x13)
            {
                if (i1 < q1_0.Length) gate.Q0 = (int)q1_0[i1++];
                if (i9 < angles.Count)
                {
                    gate.AngleLo = angles[i9].Lo;
                    gate.AngleHi = angles[i9].Hi;
                    i9++;
                }
            }
            else if (arity == 3)
            {
                if (i3 < q3_0.Length) gate.Q0 = (int)q3_0[i3];
                if (i3 < q3_1.Length) gate.Q1 = (int)q3_1[i3];
                if (i3 < q3_2.Length) gate.Q2 = (int)q3_2[i3];
                i3++;
                if (op == 0x12 && i7 < p7.Length)
                {
                    gate.Param0 = p7[i7];
                    gate.Param1 = i7 < p8.Length ? p8[i7] : 0;
                    i7++;
                }
            }
            else if (arity == 2)
            {
                if (i2 < q2_0.Length) gate.Q0 = (int)q2_0[i2];
                if (i2 < q2_1.Length) gate.Q1 = (int)q2_1[i2];
                i2++;
            }
            else if (arity == 1)
            {
                if (i1 < q1_0.Length) gate.Q0 = (int)q1_0[i1++];
            }

            if (gate.Q0.HasValue) maxQ = Math.Max(maxQ, gate.Q0.Value + 1);
            if (gate.Q1.HasValue) maxQ = Math.Max(maxQ, gate.Q1.Value + 1);
            if (gate.Q2.HasValue) maxQ = Math.Max(maxQ, gate.Q2.Value + 1);
            circuit.Ops.Add(gate);
        }

        if (circuit.QubitCount == 0) circuit.QubitCount = maxQ;
        return circuit;
    }

    public static KickmixCircuit ParseKmx(string text)
    {
        var circuit = new KickmixCircuit { QubitCount = 1 };
        int idx = 0;
        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;
            if (line.StartsWith("# @", StringComparison.Ordinal))
            {
                circuit.Ops.Add(new QuantumGateOp { Index = idx++, Opcode = 0x06, GateName = "ANNOTATION", Annotation = line[3..].Trim() });
                continue;
            }
            if (line.StartsWith('#')) continue;

            int commentPos = line.IndexOf('#');
            if (commentPos >= 0) line = line[..commentPos].Trim();
            var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;

            byte op = NameToOpcode(parts[0], out int arity);
            var gate = new QuantumGateOp { Index = idx++, Opcode = op, GateName = parts[0].ToUpperInvariant(), Arity = arity };

            var qubits = new List<int>();
            foreach (string tok in parts.Skip(1))
            {
                if ((tok.StartsWith('q') || tok.StartsWith('Q')) && int.TryParse(tok[1..], out int q))
                    qubits.Add(q);
                else if (int.TryParse(tok, out int qRaw))
                    qubits.Add(qRaw);
                else if (tok.StartsWith("angle=0x", StringComparison.OrdinalIgnoreCase) &&
                         ulong.TryParse(tok[8..], System.Globalization.NumberStyles.HexNumber, null, out ulong ang))
                    gate.AngleHi = ang;
                else if (tok.StartsWith("p0=", StringComparison.OrdinalIgnoreCase) && uint.TryParse(tok[3..], out uint p0))
                    gate.Param0 = p0;
            }

            if (qubits.Count > 0) gate.Q0 = qubits[0];
            if (qubits.Count > 1) gate.Q1 = qubits[1];
            if (qubits.Count > 2) gate.Q2 = qubits[2];
            gate.Arity = qubits.Count;
            foreach (int q in qubits) circuit.QubitCount = Math.Max(circuit.QubitCount, q + 1);
            circuit.Ops.Add(gate);
        }
        return circuit;
    }

    public byte[] ToKmbBytes()
    {
        var opcodes = new byte[Ops.Count];
        var q3_0 = new List<uint>();
        var q3_1 = new List<uint>();
        var q3_2 = new List<uint>();
        var q2_0 = new List<uint>();
        var q2_1 = new List<uint>();
        var q1_0 = new List<uint>();
        var p7 = new List<uint>();
        var p8 = new List<uint>();
        var angles = new List<(ulong Lo, ulong Hi)>();
        var annotations = new List<string>();

        for (int i = 0; i < Ops.Count; i++)
        {
            var g = Ops[i];
            opcodes[i] = g.Opcode;
            if (g.Opcode == 0x06)
            {
                annotations.Add(g.Annotation ?? "");
            }
            else if (g.Opcode == 0x13)
            {
                q1_0.Add((uint)(g.Q0 ?? 0));
                angles.Add((g.AngleLo ?? 0, g.AngleHi ?? 0));
            }
            else if (g.Arity == 3)
            {
                q3_0.Add((uint)(g.Q0 ?? 0));
                q3_1.Add((uint)(g.Q1 ?? 0));
                q3_2.Add((uint)(g.Q2 ?? 0));
                if (g.Opcode == 0x12)
                {
                    p7.Add(g.Param0 ?? 0);
                    p8.Add(g.Param1 ?? 0);
                }
            }
            else if (g.Arity == 2)
            {
                q2_0.Add((uint)(g.Q0 ?? 0));
                q2_1.Add((uint)(g.Q1 ?? 0));
            }
            else if (g.Arity == 1)
            {
                q1_0.Add((uint)(g.Q0 ?? 0));
            }
        }

        using var ms = new MemoryStream();
        ms.Write(MagicHash);
        for (int i = 0; i < 4; i++)
            WriteU32(ms, Flags[i]);

        ulong[] counts =
        {
            (ulong)opcodes.Length,
            (ulong)q3_0.Count,
            (ulong)q2_0.Count,
            (ulong)q1_0.Count,
            (ulong)p7.Count,
            (ulong)p8.Count,
            (ulong)angles.Count,
            (ulong)annotations.Count,
            0UL,
            0UL,
            (ulong)QubitCount
        };
        foreach (ulong c in counts) WriteU64(ms, c);

        if (RawHeaderSuffix.Length == 0xE1 - 0x78)
            ms.Write(RawHeaderSuffix);
        else
            ms.Write(new byte[0xE1 - 0x78]);

        WriteU64(ms, (ulong)opcodes.Length);
        ms.Write(opcodes);

        WriteU32Section(ms, 2, q3_0);
        WriteU32Section(ms, 3, q3_1);
        WriteU32Section(ms, 4, q3_2);
        WriteU32Section(ms, 5, q2_0);
        WriteU32Section(ms, 6, q2_1);
        WriteU32Section(ms, 7, q1_0);
        WriteU32Section(ms, 8, p7);
        WriteU32Section(ms, 9, p8);

        // Sec 10: angles
        WriteU64(ms, 10);
        WriteU64(ms, (ulong)(angles.Count * 16));
        foreach (var (lo, hi) in angles) { WriteU64(ms, lo); WriteU64(ms, hi); }

        // Sec 11: annotations
        var strData = new MemoryStream();
        var offsets = new List<ulong>(annotations.Count);
        foreach (string a in annotations)
        {
            offsets.Add((ulong)strData.Length);
            byte[] b = Encoding.UTF8.GetBytes("@" + a);
            strData.Write(b);
        }
        ulong sec11Len = (ulong)(8 + annotations.Count * 8 + strData.Length);
        WriteU64(ms, 11);
        WriteU64(ms, sec11Len);
        WriteU64(ms, (ulong)annotations.Count);
        foreach (ulong off in offsets) WriteU64(ms, off);
        strData.Position = 0;
        strData.CopyTo(ms);

        return ms.ToArray();
    }

    public string ToKmxText(int startGate = 0, int? maxGates = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Kickmix Circuit (.kmx) | Qubits: {QubitCount} | Total Ops: {Ops.Count}");
        int end = maxGates.HasValue ? Math.Min(Ops.Count, startGate + maxGates.Value) : Ops.Count;
        for (int i = startGate; i < end; i++)
            sb.AppendLine(Ops[i].ToKmxLine());
        return sb.ToString();
    }

    public string ToOpenQasm()
    {
        var sb = new StringBuilder();
        sb.AppendLine("OPENQASM 2.0;");
        sb.AppendLine("include \"qelib1.inc\";");
        sb.AppendLine($"qreg q[{Math.Max(1, QubitCount)}];");
        sb.AppendLine($"creg c[{Math.Max(1, QubitCount)}];");
        foreach (var op in Ops)
            sb.AppendLine(op.ToQasmLine());
        return sb.ToString();
    }

    public string ToJson()
    {
        return JsonSerializer.Serialize(new
        {
            qubits = QubitCount,
            op_count = Ops.Count,
            operations = Ops.Select(o => new
            {
                index = o.Index,
                gate = o.GateName,
                opcode = $"0x{o.Opcode:X2}",
                q0 = o.Q0,
                q1 = o.Q1,
                q2 = o.Q2,
                annotation = o.Annotation
            })
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    public string ToSvg(int startGate = 0, int gateCount = 60)
    {
        int end = Math.Min(Ops.Count, startGate + gateCount);
        int cols = Math.Max(1, end - startGate);
        int wires = Math.Clamp(QubitCount, 1, 64);
        int colW = 48, rowH = 30, leftPad = 60, topPad = 40;
        int width = leftPad + cols * colW + 40;
        int height = topPad + wires * rowH + 30;

        var sb = new StringBuilder();
        sb.AppendLine($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width}\" height=\"{height}\" style=\"background:#111318;font-family:Consolas,monospace;\">");
        for (int q = 0; q < wires; q++)
        {
            int y = topPad + q * rowH;
            sb.AppendLine($"<text x=\"10\" y=\"{y + 4}\" fill=\"#93C5FD\" font-size=\"11\">q{q}</text>");
            sb.AppendLine($"<line x1=\"{leftPad}\" y1=\"{y}\" x2=\"{width - 20}\" y2=\"{y}\" stroke=\"#334155\" stroke-width=\"1.5\"/>");
        }

        for (int i = startGate; i < end; i++)
        {
            var g = Ops[i];
            int x = leftPad + (i - startGate) * colW + colW / 2;
            var qs = new[] { g.Q0, g.Q1, g.Q2 }.Where(q => q.HasValue && q.Value < wires).Select(q => q!.Value).ToList();
            if (qs.Count > 1)
            {
                int yMin = topPad + qs.Min() * rowH;
                int yMax = topPad + qs.Max() * rowH;
                sb.AppendLine($"<line x1=\"{x}\" y1=\"{yMin}\" x2=\"{x}\" y2=\"{yMax}\" stroke=\"#60A5FA\" stroke-width=\"2\"/>");
            }
            for (int k = 0; k < qs.Count; k++)
            {
                int y = topPad + qs[k] * rowH;
                if (k < qs.Count - 1)
                    sb.AppendLine($"<circle cx=\"{x}\" cy=\"{y}\" r=\"5\" fill=\"#60A5FA\"/>");
                else
                {
                    sb.AppendLine($"<rect x=\"{x - 14}\" y=\"{y - 10}\" width=\"28\" height=\"20\" rx=\"4\" fill=\"#1E3A8A\" stroke=\"#60A5FA\"/>");
                    sb.AppendLine($"<text x=\"{x}\" y=\"{y + 4}\" fill=\"#F8FAFC\" font-size=\"10\" text-anchor=\"middle\">{System.Net.WebUtility.HtmlEncode(g.GateName)}</text>");
                }
            }
        }
        sb.AppendLine("</svg>");
        return sb.ToString();
    }

    private static void WriteU32(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); s.Write(b); }
    private static void WriteU64(Stream s, ulong v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, v); s.Write(b); }
    private static void WriteU32Section(Stream s, ulong tag, List<uint> vals)
    {
        WriteU64(s, tag);
        WriteU64(s, (ulong)(vals.Count * 4));
        Span<byte> b = stackalloc byte[4];
        foreach (uint v in vals) { BinaryPrimitives.WriteUInt32LittleEndian(b, v); s.Write(b); }
    }
}
