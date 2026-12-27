using System.Text.RegularExpressions;
using DataViewer.Core.Formats.Quantum;
using DataViewer.Core.Models;

namespace DataViewer.Core.Formats.Quantum;

/// <summary>
/// Parses OpenQASM 2.0/3.0 (.qasm) files into KickmixCircuit so they can be viewed
/// graphically, edited, reconnected, and exported to .kmb / .kmx / .svg / .json!
/// </summary>
public static partial class QasmParser
{
    [GeneratedRegex(@"^([a-zA-Z_][a-zA-Z0-9_]*)\s*(?:\([^)]*\))?\s+(.+);$", RegexOptions.Compiled)]
    private static partial Regex GateRegex();

    [GeneratedRegex(@"q\[(\d+)\]", RegexOptions.Compiled)]
    private static partial Regex QubitRegex();

    public static KickmixCircuit Parse(string qasmText)
    {
        var circuit = new KickmixCircuit { QubitCount = 1 };
        int idx = 0;
        foreach (string raw in qasmText.Split('\n'))
        {
            string line = raw.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith("//") || line.StartsWith("OPENQASM") || line.StartsWith("include") || line.StartsWith("qreg") || line.StartsWith("creg"))
                continue;

            var m = GateRegex().Match(line);
            if (!m.Success) continue;

            string gName = m.Groups[1].Value.ToUpperInvariant();
            if (gName == "MEASURE") gName = "MX";

            var qs = QubitRegex().Matches(m.Groups[2].Value).Select(qm => int.Parse(qm.Groups[1].Value)).ToList();
            byte op = KickmixCircuit.NameToOpcode(gName, out _);
            var gate = new QuantumGateOp
            {
                Index = idx++,
                Opcode = op,
                GateName = gName,
                Q0 = qs.Count > 0 ? qs[0] : null,
                Q1 = qs.Count > 1 ? qs[1] : null,
                Q2 = qs.Count > 2 ? qs[2] : null,
                Arity = qs.Count
            };
            foreach (int q in qs) circuit.QubitCount = Math.Max(circuit.QubitCount, q + 1);
            circuit.Ops.Add(gate);
        }
        return circuit;
    }
}
