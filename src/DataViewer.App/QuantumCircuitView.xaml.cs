using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using DataViewer.Core.Formats.Quantum;
using Microsoft.Win32;

namespace DataViewer.App;

public partial class QuantumCircuitView : UserControl
{
    private KickmixHandler? _handler;
    private int _startGate = 0;
    private int _windowSize = 120;
    private int _selectedGateIdx = -1;

    public event Action? CircuitModified;

    public QuantumCircuitView()
    {
        InitializeComponent();
    }

    public void Bind(KickmixHandler handler, int startGate, int windowSize)
    {
        _handler = handler;
        _startGate = startGate;
        _windowSize = Math.Min(windowSize, 200); // cap visual columns per section for 60fps
        RenderCircuit();
        RefreshKmxText();
    }

    private void RenderCircuit()
    {
        CircuitCanvas.Children.Clear();
        if (_handler is null) return;

        var circuit = _handler.Circuit;
        int endGate = Math.Min(circuit.Ops.Count, _startGate + _windowSize);
        int cols = Math.Max(1, endGate - _startGate);

        // Determine visible qubits (all qubits up to QubitCount, capped at 128 for canvas height)
        int wires = Math.Clamp(circuit.QubitCount, 1, 128);
        double leftPad = 68;
        double topPad = 42;
        double colW = 54;
        double rowH = 32;

        CircuitCanvas.Width = leftPad + cols * colW + 40;
        CircuitCanvas.Height = topPad + wires * rowH + 30;

        var wireBrush = new SolidColorBrush(Color.FromRgb(48, 56, 72));
        var labelBrush = new SolidColorBrush(Color.FromRgb(147, 197, 253));
        var controlBrush = new SolidColorBrush(Color.FromRgb(96, 165, 250));
        var selectedBrush = new SolidColorBrush(Color.FromRgb(245, 158, 11));

        // Draw qubit wires
        for (int q = 0; q < wires; q++)
        {
            double y = topPad + q * rowH;
            var lbl = new TextBlock
            {
                Text = $"q{q}",
                Foreground = labelBrush,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold
            };
            Canvas.SetLeft(lbl, 12);
            Canvas.SetTop(lbl, y - 8);
            CircuitCanvas.Children.Add(lbl);

            var line = new Line
            {
                X1 = leftPad,
                Y1 = y,
                X2 = CircuitCanvas.Width - 20,
                Y2 = y,
                Stroke = wireBrush,
                StrokeThickness = 1.5
            };
            CircuitCanvas.Children.Add(line);
        }

        // Draw gates in the current section window
        for (int i = _startGate; i < endGate; i++)
        {
            var g = circuit.Ops[i];
            double x = leftPad + (i - _startGate) * colW + colW / 2.0;
            bool isSelected = g.Index == _selectedGateIdx;

            // Gate index header
            var idxLbl = new TextBlock
            {
                Text = i.ToString(),
                Foreground = isSelected ? selectedBrush : new SolidColorBrush(Color.FromRgb(100, 116, 139)),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 9
            };
            Canvas.SetLeft(idxLbl, x - 10);
            Canvas.SetTop(idxLbl, 6);
            CircuitCanvas.Children.Add(idxLbl);

            if (g.Opcode == 0x06) // Annotation
            {
                var ann = new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
                    BorderBrush = isSelected ? selectedBrush : new SolidColorBrush(Color.FromRgb(71, 85, 105)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(3, 1, 3, 1),
                    Cursor = Cursors.Hand,
                    Tag = g.Index,
                    Child = new TextBlock
                    {
                        Text = g.Annotation?.Length > 12 ? g.Annotation[..12] : (g.Annotation ?? "@"),
                        Foreground = new SolidColorBrush(Color.FromRgb(253, 224, 71)),
                        FontSize = 9,
                        FontFamily = new FontFamily("Consolas")
                    }
                };
                ann.MouseLeftButtonDown += GateElement_Click;
                Canvas.SetLeft(ann, x - 22);
                Canvas.SetTop(ann, 20);
                CircuitCanvas.Children.Add(ann);
                continue;
            }

            var qs = new[] { g.Q0, g.Q1, g.Q2 }.Where(q => q.HasValue && q.Value >= 0 && q.Value < wires).Select(q => q!.Value).ToList();
            if (qs.Count == 0) continue;

            if (qs.Count > 1)
            {
                double yMin = topPad + qs.Min() * rowH;
                double yMax = topPad + qs.Max() * rowH;
                var vLine = new Line
                {
                    X1 = x,
                    Y1 = yMin,
                    X2 = x,
                    Y2 = yMax,
                    Stroke = isSelected ? selectedBrush : controlBrush,
                    StrokeThickness = isSelected ? 2.5 : 2.0
                };
                CircuitCanvas.Children.Add(vLine);
            }

            for (int k = 0; k < qs.Count; k++)
            {
                double y = topPad + qs[k] * rowH;
                bool isControl = k < qs.Count - 1 && (g.GateName is "CX" or "CCX" or "CZ" or "CCZ" or "CCX_FB");

                if (isControl)
                {
                    var dot = new Ellipse
                    {
                        Width = 10,
                        Height = 10,
                        Fill = isSelected ? selectedBrush : controlBrush,
                        Cursor = Cursors.Hand,
                        Tag = g.Index
                    };
                    dot.MouseLeftButtonDown += GateElement_Click;
                    Canvas.SetLeft(dot, x - 5);
                    Canvas.SetTop(dot, y - 5);
                    CircuitCanvas.Children.Add(dot);
                }
                else
                {
                    var boxBrush = GetGateFill(g.GateName);
                    var border = new Border
                    {
                        Width = 34,
                        Height = 22,
                        CornerRadius = new CornerRadius(4),
                        Background = boxBrush,
                        BorderBrush = isSelected ? selectedBrush : controlBrush,
                        BorderThickness = new Thickness(isSelected ? 2 : 1.2),
                        Cursor = Cursors.Hand,
                        Tag = g.Index,
                        Child = new TextBlock
                        {
                            Text = g.GateName is "CX" or "CCX" ? "⊕" : g.GateName,
                            Foreground = Brushes.White,
                            FontFamily = new FontFamily("Consolas"),
                            FontSize = g.GateName is "CX" or "CCX" ? 14 : 10,
                            FontWeight = FontWeights.Bold,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    };
                    border.MouseLeftButtonDown += GateElement_Click;
                    Canvas.SetLeft(border, x - 17);
                    Canvas.SetTop(border, y - 11);
                    CircuitCanvas.Children.Add(border);
                }
            }
        }
    }

    private static Brush GetGateFill(string gateName) => gateName switch
    {
        "H" => new SolidColorBrush(Color.FromRgb(30, 64, 175)),
        "X" or "CX" or "CCX" => new SolidColorBrush(Color.FromRgb(6, 95, 70)),
        "Z" or "CZ" or "CCZ" or "S" or "T" or "PHASE" => new SolidColorBrush(Color.FromRgb(109, 40, 217)),
        "MX" or "MZ" or "RESET" => new SolidColorBrush(Color.FromRgb(180, 83, 9)),
        _ => new SolidColorBrush(Color.FromRgb(51, 65, 85))
    };

    private void GateElement_Click(object sender, MouseButtonEventArgs e)
    {
        if (_handler is null || sender is not FrameworkElement fe || fe.Tag is not int idx) return;
        if (idx < 0 || idx >= _handler.Circuit.Ops.Count) return;

        _selectedGateIdx = idx;
        var g = _handler.Circuit.Ops[idx];
        TxtSelectedIdx.Text = g.Index.ToString();
        CmbGateName.Text = g.GateName;
        TxtQ0.Text = g.Q0?.ToString() ?? "";
        TxtQ1.Text = g.Q1?.ToString() ?? "";
        TxtQ2.Text = g.Q2?.ToString() ?? "";
        RenderCircuit();
    }

    private void BtnApplyGate_Click(object sender, RoutedEventArgs e)
    {
        if (_handler is null || _selectedGateIdx < 0 || _selectedGateIdx >= _handler.Circuit.Ops.Count) return;
        var g = _handler.Circuit.Ops[_selectedGateIdx];
        g.GateName = CmbGateName.Text.Trim().ToUpperInvariant();
        g.Opcode = KickmixCircuit.NameToOpcode(g.GateName, out int arity);
        g.Q0 = int.TryParse(TxtQ0.Text, out int q0) ? q0 : null;
        g.Q1 = int.TryParse(TxtQ1.Text, out int q1) ? q1 : null;
        g.Q2 = int.TryParse(TxtQ2.Text, out int q2) ? q2 : null;
        g.Arity = new[] { g.Q0, g.Q1, g.Q2 }.Count(x => x.HasValue);

        foreach (int? q in new[] { g.Q0, g.Q1, g.Q2 })
            if (q.HasValue && q.Value + 1 > _handler.Circuit.QubitCount)
                _handler.Circuit.QubitCount = q.Value + 1;

        _handler.MarkDirty();
        RenderCircuit();
        RefreshKmxText();
        CircuitModified?.Invoke();
    }

    private void BtnInsertGate_Click(object sender, RoutedEventArgs e)
    {
        if (_handler is null) return;
        int insertAt = _selectedGateIdx >= 0 ? _selectedGateIdx + 1 : _startGate;
        string name = string.IsNullOrWhiteSpace(CmbGateName.Text) ? "H" : CmbGateName.Text.Trim().ToUpperInvariant();
        byte op = KickmixCircuit.NameToOpcode(name, out _);
        int? q0 = int.TryParse(TxtQ0.Text, out int v0) ? v0 : 0;
        int? q1 = int.TryParse(TxtQ1.Text, out int v1) ? v1 : null;
        int? q2 = int.TryParse(TxtQ2.Text, out int v2) ? v2 : null;

        var newOp = new QuantumGateOp
        {
            Index = insertAt,
            Opcode = op,
            GateName = name,
            Q0 = q0,
            Q1 = q1,
            Q2 = q2,
            Arity = new[] { q0, q1, q2 }.Count(x => x.HasValue)
        };
        _handler.Circuit.Ops.Insert(Math.Clamp(insertAt, 0, _handler.Circuit.Ops.Count), newOp);
        for (int i = 0; i < _handler.Circuit.Ops.Count; i++) _handler.Circuit.Ops[i].Index = i;
        _selectedGateIdx = insertAt;
        _handler.MarkDirty();
        RenderCircuit();
        RefreshKmxText();
        CircuitModified?.Invoke();
    }

    private void BtnDeleteGate_Click(object sender, RoutedEventArgs e)
    {
        if (_handler is null || _selectedGateIdx < 0 || _selectedGateIdx >= _handler.Circuit.Ops.Count) return;
        _handler.Circuit.Ops.RemoveAt(_selectedGateIdx);
        for (int i = 0; i < _handler.Circuit.Ops.Count; i++) _handler.Circuit.Ops[i].Index = i;
        _selectedGateIdx = -1;
        TxtSelectedIdx.Text = "--";
        _handler.MarkDirty();
        RenderCircuit();
        RefreshKmxText();
        CircuitModified?.Invoke();
    }

    private void RefreshKmxText()
    {
        if (_handler is null) return;
        if (ChkFullKmx.IsChecked == true)
        {
            TxtKmxEditor.Text = _handler.Circuit.ToKmxText();
            TxtKmxInfo.Text = $"Full circuit ({_handler.Circuit.Ops.Count:N0} ops)";
        }
        else
        {
            TxtKmxEditor.Text = _handler.Circuit.ToKmxText(_startGate, _windowSize);
            TxtKmxInfo.Text = $"Section gates {_startGate:N0}..{Math.Min(_handler.Circuit.Ops.Count, _startGate + _windowSize):N0} (read-only slice unless Full Circuit is checked)";
        }
    }

    private void BtnApplyKmxText_Click(object sender, RoutedEventArgs e)
    {
        if (_handler is null) return;
        if (ChkFullKmx.IsChecked != true)
        {
            MessageBox.Show("Check 'Load Full Circuit' before applying full .kmx text edits so the rest of the circuit isn't truncated.", "Full Circuit Required", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _handler.ReplaceFromKmx(TxtKmxEditor.Text);
        RenderCircuit();
        CircuitModified?.Invoke();
    }

    private void ChkFullKmx_Changed(object sender, RoutedEventArgs e) => RefreshKmxText();
    private void TabsQuantum_SelectionChanged(object sender, SelectionChangedEventArgs e) { }

    private void SldZoom_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (CanvasScale is not null)
        {
            CanvasScale.ScaleX = e.NewValue;
            CanvasScale.ScaleY = e.NewValue;
        }
    }

    private void BtnExportKmx_Click(object sender, RoutedEventArgs e) => ExportWithFilter("Kickmix Text (*.kmx)|*.kmx", ".kmx");
    private void BtnExportQasm_Click(object sender, RoutedEventArgs e) => ExportWithFilter("OpenQASM 2.0 (*.qasm)|*.qasm", ".qasm");
    private void BtnExportJson_Click(object sender, RoutedEventArgs e) => ExportWithFilter("JSON Netlist (*.json)|*.json", ".json");
    private void BtnExportSvg_Click(object sender, RoutedEventArgs e) => ExportWithFilter("SVG Circuit Diagram (*.svg)|*.svg", ".svg");

    private async void ExportWithFilter(string filter, string defaultExt)
    {
        if (_handler is null) return;
        var dlg = new SaveFileDialog
        {
            Filter = filter,
            FileName = System.IO.Path.GetFileNameWithoutExtension(_handler.Summary.Path) + defaultExt
        };
        if (dlg.ShowDialog() == true)
        {
            if (defaultExt == ".svg")
                await File.WriteAllTextAsync(dlg.FileName, _handler.Circuit.ToSvg(_startGate, _windowSize));
            else
                await _handler.SaveAsync(dlg.FileName);
            MessageBox.Show($"Exported successfully to:\n{dlg.FileName}", "Export Complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
}
