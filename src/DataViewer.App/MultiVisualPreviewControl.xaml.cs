using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using System.Xml.Linq;
using DataViewer.Core.Formats.Bio;
using DataViewer.Core.Memory;
using DataViewer.Core.Models;

namespace DataViewer.App;

public partial class MultiVisualPreviewControl : UserControl
{
    private string _currentPath = string.Empty;
    private IDataFileSession? _session;
    private TabularPage? _page;
    private Point _panStart;
    private bool _isPanning;
    private MediaPlayer? _audioPlayer;
    private double _zoom = 1.0;
    private UIElement? _selectedEntity;
    private bool _isDraggingEntity;
    private Point _entityDragStart;
    private readonly DispatcherTimer _rotateTimer;

    public MultiVisualPreviewControl()
    {
        InitializeComponent();
        _rotateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _rotateTimer.Tick += (_, _) =>
        {
            if (Rb3D.IsChecked != true) Rb3D.IsChecked = true;
            double next = SldYaw.Value + 2.0;
            if (next > 180) next = -180;
            SldYaw.Value = next;
        };
    }

    private void RenderCurrentMode()
    {
        if (_session is null) return;
        _selectedEntity = null;
        RenderCanvas.Children.Clear();
        RasterImage.Visibility = Visibility.Collapsed;
        RenderCanvas.Visibility = Visibility.Visible;
        Panel2D3D.Visibility = Visibility.Collapsed;
        PanelAudio.Visibility = Visibility.Collapsed;
        PanelEmbedding.Visibility = Visibility.Collapsed;

        string ext = System.IO.Path.GetExtension(_currentPath).ToLowerInvariant();
        string fmt = _session.Summary.FormatName;

        if (ext is ".png" or ".jpg" or ".jpeg")
        {
            TxtModeLabel.Text = "Raster Image Preview:";
            RenderRasterImage(_currentPath);
        }
        else if (ext == ".svg")
        {
            TxtModeLabel.Text = "Vector SVG Preview:";
            if (ChkShowCoords.IsChecked == true) DrawCoordinateGrid(1000, 600, "X", "Y");
            RenderSvg(_currentPath);
        }
        else if (ext == ".wkt")
        {
            TxtModeLabel.Text = "WKT Geometry Preview:";
            if (ChkShowCoords.IsChecked == true) DrawCoordinateGrid(1000, 600, "Lon/X", "Lat/Y");
            RenderWkt(_currentPath);
        }
        else if (ext == ".geojson")
        {
            TxtModeLabel.Text = "GeoJSON Map Preview:";
            if (ChkShowCoords.IsChecked == true) DrawCoordinateGrid(1000, 600, "Lon", "Lat");
            RenderGeoJson(_currentPath);
        }
        else if (ext == ".kml")
        {
            TxtModeLabel.Text = "KML Map Preview:";
            if (ChkShowCoords.IsChecked == true) DrawCoordinateGrid(1000, 600, "Lon", "Lat");
            RenderKml(_currentPath);
        }
        else if (ext == ".shp")
        {
            TxtModeLabel.Text = "ESRI Shapefile Preview:";
            if (ChkShowCoords.IsChecked == true) DrawCoordinateGrid(1000, 600, "X", "Y");
            RenderShapefile(_currentPath);
        }
        else if (ext is ".tsv" or ".csv")
        {
            TxtModeLabel.Text = "Tabular / Edge-List Visual:";
            if (ChkShowCoords.IsChecked == true) DrawCoordinateGrid(1000, 600, "Index", "Value");
            RenderCsvTsvVisual();
        }
        else if (ext == ".wav")
        {
            TxtModeLabel.Text = "Audio Waveform (Audacity Style):";
            PanelAudio.Visibility = Visibility.Visible;
            RenderWavWaveform();
        }
        else if (ext is ".vec" or ".fvecs" or ".ivecs" or ".bvecs")
        {
            TxtModeLabel.Text = "Embedding Visualizer:";
            PanelEmbedding.Visibility = Visibility.Visible;
            if (ChkShowCoords.IsChecked == true) DrawCoordinateGrid(1000, 600, "PC1 / Axis", "PC2 / Value");
            RenderEmbeddings();
        }
        else if (ext is ".faiss" or ".index" or ".ann" or ".bin" or ".dat")
        {
            TxtModeLabel.Text = "Vector Index / Binary Heatmap:";
            RenderBinaryHeatmap(_currentPath);
        }
        else if (ext is ".fasta" or ".fa" or ".fna" or ".fastq" or ".fq")
        {
            TxtModeLabel.Text = "DNA Chain Visual:";
            Panel2D3D.Visibility = Visibility.Visible;
            RenderDna();
        }
        else if (ext is ".pdb" or ".ent" or ".obj")
        {
            TxtModeLabel.Text = ext == ".obj" ? "3D Mesh Geometry:" : "Protein 3D Structure:";
            Panel2D3D.Visibility = Visibility.Visible;
            Rb3D.IsChecked = true;
            if (ChkShowCoords.IsChecked == true) DrawCoordinateGrid(1000, 600, "X", "Y");
            Render3DStructure();
        }
        else if (ext is ".dot" or ".gml" or ".graphml" or ".gexf" or ".cyjs" or ".onnx" || fmt.Contains("Sparse", StringComparison.OrdinalIgnoreCase))
        {
            TxtModeLabel.Text = "Graph Visualization (Nodes & Edges):";
            if (ChkShowCoords.IsChecked == true) DrawCoordinateGrid(1000, 600, "X", "Y");
            RenderGraph();
        }
        else
        {
            TxtModeLabel.Text = "Summary Preview:";
            DrawCenteredMessage($"Rendered preview for {fmt}\nUse Tabular, Source Code, Metadata Tree, or Hex tabs to inspect.");
        }

        AttachEntityEditingHandlers();
    }

    public void Bind(IDataFileSession session, TabularPage? page)
    {
        _session = session;
        _page = page;
        _currentPath = session.Summary.Path;
        _audioPlayer?.Stop();
        _audioPlayer?.Close();
        _audioPlayer = null;
        _rotateTimer.Stop();
        if (ChkAutoRotate is not null) ChkAutoRotate.IsChecked = false;
        ResetViewTransforms();
        RenderCurrentMode();
    }

    private void RenderRasterImage(string path)
    {
        RenderCanvas.Visibility = Visibility.Collapsed;
        RasterImage.Visibility = Visibility.Visible;
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.UriSource = new Uri(path);
        bmp.EndInit();
        RasterImage.Source = bmp;
    }

    private void RenderSvg(string path)
    {
        try
        {
            var doc = XDocument.Load(path);
            if (doc.Root is null) return;

            double vbX = 0, vbY = 0, vbW = 400, vbH = 400;
            var vb = doc.Root.Attribute("viewBox")?.Value?.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
            if (vb is { Length: 4 })
            {
                double.TryParse(vb[0], NumberStyles.Any, CultureInfo.InvariantCulture, out vbX);
                double.TryParse(vb[1], NumberStyles.Any, CultureInfo.InvariantCulture, out vbY);
                double.TryParse(vb[2], NumberStyles.Any, CultureInfo.InvariantCulture, out vbW);
                double.TryParse(vb[3], NumberStyles.Any, CultureInfo.InvariantCulture, out vbH);
            }
            else
            {
                vbW = DAttr(doc.Root, "width", 400);
                vbH = DAttr(doc.Root, "height", 400);
            }

            double scale = Math.Min(650.0 / Math.Max(1, vbW), 450.0 / Math.Max(1, vbH));
            var svgRoot = new Canvas { Width = vbW, Height = vbH };
            svgRoot.RenderTransform = new TransformGroup
            {
                Children = new TransformCollection
                {
                    new TranslateTransform(-vbX, -vbY),
                    new ScaleTransform(scale, scale),
                    new TranslateTransform(60, 40)
                }
            };
            RenderCanvas.Children.Add(svgRoot);

            foreach (var el in doc.Root.Descendants())
            {
                string tag = el.Name.LocalName.ToLowerInvariant();
                var fill = ParseBrush(el.Attribute("fill")?.Value, tag is "line" or "polyline" ? Brushes.Transparent : Brushes.CornflowerBlue);
                var stroke = ParseBrush(el.Attribute("stroke")?.Value, tag is "path" or "polygon" or "rect" or "circle" ? Brushes.Transparent : Brushes.White);
                double sw = double.TryParse(el.Attribute("stroke-width")?.Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double w) ? w : 1.5;

                if (tag == "circle")
                {
                    double cx = DAttr(el, "cx"), cy = DAttr(el, "cy"), r = DAttr(el, "r", 20);
                    var c = new Ellipse { Width = r * 2, Height = r * 2, Fill = fill, Stroke = stroke, StrokeThickness = sw };
                    Canvas.SetLeft(c, cx - r); Canvas.SetTop(c, cy - r);
                    svgRoot.Children.Add(c);
                }
                else if (tag == "ellipse")
                {
                    double cx = DAttr(el, "cx"), cy = DAttr(el, "cy"), rx = DAttr(el, "rx", 20), ry = DAttr(el, "ry", 10);
                    var c = new Ellipse { Width = rx * 2, Height = ry * 2, Fill = fill, Stroke = stroke, StrokeThickness = sw };
                    Canvas.SetLeft(c, cx - rx); Canvas.SetTop(c, cy - ry);
                    svgRoot.Children.Add(c);
                }
                else if (tag == "rect")
                {
                    double x = DAttr(el, "x"), y = DAttr(el, "y"), rw = DAttr(el, "width", 40), rh = DAttr(el, "height", 20);
                    var rect = new Rectangle { Width = rw, Height = rh, RadiusX = DAttr(el, "rx"), RadiusY = DAttr(el, "ry"), Fill = fill, Stroke = stroke, StrokeThickness = sw };
                    Canvas.SetLeft(rect, x); Canvas.SetTop(rect, y);
                    svgRoot.Children.Add(rect);
                }
                else if (tag == "line")
                {
                    svgRoot.Children.Add(new Line { X1 = DAttr(el, "x1"), Y1 = DAttr(el, "y1"), X2 = DAttr(el, "x2"), Y2 = DAttr(el, "y2"), Stroke = stroke, StrokeThickness = sw });
                }
                else if (tag is "polygon" or "polyline")
                {
                    var pts = ParseSvgPoints(el.Attribute("points")?.Value);
                    if (pts.Count > 0)
                    {
                        if (tag == "polygon")
                            svgRoot.Children.Add(new Polygon { Points = pts, Fill = fill, Stroke = stroke, StrokeThickness = sw });
                        else
                            svgRoot.Children.Add(new Polyline { Points = pts, Fill = fill, Stroke = stroke, StrokeThickness = sw });
                    }
                }
                else if (tag == "path")
                {
                    string? d = el.Attribute("d")?.Value;
                    if (!string.IsNullOrWhiteSpace(d))
                    {
                        try
                        {
                            svgRoot.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse(d), Fill = fill, Stroke = stroke, StrokeThickness = sw });
                        }
                        catch { }
                    }
                }
                else if (tag == "text")
                {
                    var tb = new TextBlock { Text = el.Value, Foreground = fill == Brushes.Transparent ? Brushes.White : fill, FontSize = DAttr(el, "font-size", 12) };
                    Canvas.SetLeft(tb, DAttr(el, "x")); Canvas.SetTop(tb, DAttr(el, "y") - 12);
                    svgRoot.Children.Add(tb);
                }
            }
        }
        catch (Exception ex)
        {
            DrawCenteredMessage($"SVG Render Error: {ex.Message}");
        }
    }

    private static PointCollection ParseSvgPoints(string? raw)
    {
        var pc = new PointCollection();
        if (string.IsNullOrWhiteSpace(raw)) return pc;
        var nums = Regex.Matches(raw, @"-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?");
        for (int i = 0; i + 1 < nums.Count; i += 2)
            pc.Add(new Point(double.Parse(nums[i].Value, CultureInfo.InvariantCulture), double.Parse(nums[i + 1].Value, CultureInfo.InvariantCulture)));
        return pc;
    }

    private void RenderWavWaveform()
    {
        var samples = ReadWavPcmSamples(2000);
        if (samples.Count == 0)
        {
            DrawCenteredMessage("No PCM audio samples found in WAV file.");
            return;
        }

        // Audacity-style Track Background, +1.0 / 0.0 / -1.0 Vertical Amplitude Ruler, Time Ruler & Min/Max Envelope Fill
        double left = 60, top = 45, w = 1040, h = 340, midY = top + h / 2.0;

        // Track background
        var trackBg = new Rectangle { Width = w, Height = h, Fill = new SolidColorBrush(Color.FromRgb(26, 30, 38)), Stroke = Brushes.DimGray, StrokeThickness = 1 };
        Canvas.SetLeft(trackBg, left); Canvas.SetTop(trackBg, top);
        RenderCanvas.Children.Add(trackBg);

        // Vertical amplitude ruler (+1.0, +0.5, 0.0, -0.5, -1.0)
        foreach (var (val, lbl) in new[] { (1.0, "+1.0"), (0.5, "+0.5"), (0.0, " 0.0"), (-0.5, "-0.5"), (-1.0, "-1.0") })
        {
            double y = midY - val * (h * 0.45);
            RenderCanvas.Children.Add(new Line { X1 = left - 5, Y1 = y, X2 = left + w, Y2 = y, Stroke = val == 0 ? Brushes.LightSlateGray : new SolidColorBrush(Color.FromArgb(60, 148, 163, 184)), StrokeThickness = val == 0 ? 1.2 : 0.8 });
            if (ChkShowCoords.IsChecked == true)
            {
                var tb = new TextBlock { Text = lbl, Foreground = Brushes.LightGray, FontSize = 10, FontFamily = new FontFamily("Consolas") };
                Canvas.SetLeft(tb, 12); Canvas.SetTop(tb, y - 7);
                RenderCanvas.Children.Add(tb);
            }
        }

        // Time ruler along top
        int count = samples.Count;
        if (ChkShowCoords.IsChecked == true)
        {
            for (int t = 0; t <= 10; t++)
            {
                double x = left + (t / 10.0) * w;
                RenderCanvas.Children.Add(new Line { X1 = x, Y1 = top - 6, X2 = x, Y2 = top, Stroke = Brushes.LightGray, StrokeThickness = 1 });
                var tb = new TextBlock { Text = $"{(int)(t * count / 10.0)}", Foreground = Brushes.LightGray, FontSize = 9, FontFamily = new FontFamily("Consolas") };
                Canvas.SetLeft(tb, x - 8); Canvas.SetTop(tb, top - 22);
                RenderCanvas.Children.Add(tb);
            }
        }

        // Audacity classic blue (#5886D6 / #93C5FD) min/max envelope
        var envBrush = new SolidColorBrush(Color.FromRgb(88, 134, 214));
        var peakBrush = new SolidColorBrush(Color.FromRgb(147, 197, 253));
        int bins = Math.Min((int)w, count);
        int samplesPerBin = Math.Max(1, count / bins);

        for (int b = 0; b < bins; b++)
        {
            double minV = 0, maxV = 0;
            for (int k = 0; k < samplesPerBin && b * samplesPerBin + k < count; k++)
            {
                double s = samples[b * samplesPerBin + k];
                if (s < minV) minV = s;
                if (s > maxV) maxV = s;
            }
            double x = left + (b / (double)Math.Max(1, bins - 1)) * w;
            double yTop = midY - maxV * (h * 0.45);
            double yBot = midY - minV * (h * 0.45);
            RenderCanvas.Children.Add(new Line { X1 = x, Y1 = yTop, X2 = x, Y2 = Math.Max(yTop + 1, yBot), Stroke = envBrush, StrokeThickness = Math.Max(1.5, w / bins) });
            RenderCanvas.Children.Add(new Line { X1 = x, Y1 = yTop, X2 = x, Y2 = yTop + 1.5, Stroke = peakBrush, StrokeThickness = 1.5 });
        }
    }

    private List<double> ReadWavPcmSamples(int maxSamples)
    {
        var list = new List<double>();
        if (!File.Exists(_currentPath)) return list;
        byte[] data = File.ReadAllBytes(_currentPath);
        int pos = 12;
        int channels = 1, bitsPerSample = 16;
        while (pos + 8 <= data.Length)
        {
            string id = System.Text.Encoding.ASCII.GetString(data, pos, 4);
            int sz = BitConverter.ToInt32(data, pos + 4);
            if (id == "fmt " && sz >= 16 && pos + 24 <= data.Length)
            {
                channels = BitConverter.ToInt16(data, pos + 10);
                bitsPerSample = BitConverter.ToInt16(data, pos + 22);
            }
            else if (id == "data")
            {
                int start = pos + 8;
                int bytesPerSample = Math.Max(1, bitsPerSample / 8);
                int stride = Math.Max(1, channels * bytesPerSample);
                for (int off = start; off + bytesPerSample <= Math.Min(data.Length, start + sz) && list.Count < maxSamples; off += stride)
                {
                    double norm = bytesPerSample == 2
                        ? BitConverter.ToInt16(data, off) / 32768.0
                        : (data[off] - 128) / 128.0;
                    list.Add(norm);
                }
                break;
            }
            pos += 8 + sz + (sz % 2);
        }
        return list;
    }

    private void RenderDna()
    {
        RenderCanvas.Children.Clear();
        string seq = ExtractFirstDnaSequence();
        if (string.IsNullOrEmpty(seq))
        {
            DrawCenteredMessage("No DNA sequence found in current view.");
            return;
        }
        seq = seq.Length > 80 ? seq[..80] : seq;

        if (Rb3D.IsChecked == true)
        {
            // 3D Double Helix projection
            double yaw = SldYaw.Value * Math.PI / 180.0;
            double pitch = SldPitch.Value * Math.PI / 180.0;
            double cx = 500, cy = 260, radius = 90;

            for (int i = 0; i < seq.Length; i++)
            {
                double t = i * 0.35;
                double y3 = (i - seq.Length / 2.0) * 14;
                var p1 = Project3D(Math.Cos(t) * radius, y3, Math.Sin(t) * radius, yaw, pitch, cx, cy);
                var p2 = Project3D(Math.Cos(t + Math.PI) * radius, y3, Math.Sin(t + Math.PI) * radius, yaw, pitch, cx, cy);

                char b = char.ToUpperInvariant(seq[i]);
                var br = BaseBrush(b);
                RenderCanvas.Children.Add(new Line { X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y, Stroke = br, StrokeThickness = 2 });
                DrawDot(p1, 5, br, b.ToString());
                DrawDot(p2, 5, BaseBrush(Complement(b)), Complement(b).ToString());
            }
        }
        else
        {
            // 2D Base-Pair Chain
            double x0 = 40, yTop = 120, yBot = 210, step = 28;
            for (int i = 0; i < seq.Length; i++)
            {
                char b = char.ToUpperInvariant(seq[i]);
                char c = Complement(b);
                double x = x0 + i * step;
                RenderCanvas.Children.Add(new Line { X1 = x, Y1 = yTop + 12, X2 = x, Y2 = yBot - 12, Stroke = Brushes.Gray, StrokeThickness = 1.5 });
                DrawBaseBox(x - 10, yTop - 12, b);
                DrawBaseBox(x - 10, yBot - 12, c);
            }
        }
    }

    private void Render3DStructure()
    {
        RenderCanvas.Children.Clear();
        double yaw = SldYaw.Value * Math.PI / 180.0;
        double pitch = SldPitch.Value * Math.PI / 180.0;
        double cx = 500, cy = 280;

        if (_session is ProteinStructureHandler pdb)
        {
            var atoms = pdb.Atoms.Take(1500).ToList();
            if (atoms.Count == 0) { DrawCenteredMessage("No ATOM records found in PDB."); return; }

            if (Rb2D.IsChecked == true)
            {
                // AlphaFold-style 2D Residue Contact / Distance Map + pLDDT Confidence Strip
                var caAtoms = atoms.Where(a => a.AtomName == "CA").ToList();
                if (caAtoms.Count == 0) caAtoms = atoms.Take(60).ToList();
                int n = Math.Min(caAtoms.Count, 50);
                double cell = Math.Max(6, Math.Min(28, 340.0 / n));
                double ox = 80, oy = 50;

                for (int i = 0; i < n; i++)
                {
                    for (int j = 0; j < n; j++)
                    {
                        var a = caAtoms[i]; var b = caAtoms[j];
                        double dist = Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z));
                        double t = Math.Clamp(1.0 - dist / 20.0, 0, 1);
                        var rect = new Rectangle
                        {
                            Width = cell - 0.5,
                            Height = cell - 0.5,
                            Fill = new SolidColorBrush(Color.FromRgb((byte)(t * 20), (byte)(t * 180 + 20), (byte)(t * 230 + 25))),
                            ToolTip = $"{a.ResName}{a.ResSeq} - {b.ResName}{b.ResSeq}: {dist:F2} Å"
                        };
                        Canvas.SetLeft(rect, ox + j * cell); Canvas.SetTop(rect, oy + i * cell);
                        RenderCanvas.Children.Add(rect);
                    }
                    // pLDDT bar on the right
                    var pBrush = AlphaFoldConfidenceBrush(caAtoms[i].BFactor);
                    var pBar = new Rectangle { Width = 14, Height = cell - 0.5, Fill = pBrush, ToolTip = $"{caAtoms[i].ResName}{caAtoms[i].ResSeq} pLDDT: {caAtoms[i].BFactor:F1}" };
                    Canvas.SetLeft(pBar, ox + n * cell + 16); Canvas.SetTop(pBar, oy + i * cell);
                    RenderCanvas.Children.Add(pBar);
                }

                if (ChkShowLabels.IsChecked == true)
                {
                    DrawAlphaFoldLegend(ox + n * cell + 50, oy);
                }
                return;
            }

            // AlphaFold-style 3D Render: Z-sorted shaded spheres + ribbon backbone + pLDDT colors
            float mx = atoms.Average(a => a.X), my = atoms.Average(a => a.Y), mz = atoms.Average(a => a.Z);
            float maxR = atoms.Max(a => MathF.Sqrt((a.X - mx) * (a.X - mx) + (a.Y - my) * (a.Y - my) + (a.Z - mz) * (a.Z - mz)));
            float scale = 190f / Math.Max(0.5f, maxR);
            bool solid = ChkSolid3D.IsChecked == true;

            var projected = new List<(int Idx, Point Pt, double Z)>(atoms.Count);
            for (int i = 0; i < atoms.Count; i++)
            {
                var a = atoms[i];
                var (pt, zDepth) = Project3DWithDepth((a.X - mx) * scale, -(a.Y - my) * scale, (a.Z - mz) * scale, yaw, pitch, cx, cy);
                projected.Add((i, pt, zDepth));
            }

            // Draw bonds & CA ribbon first
            Point? prevCa = null;
            for (int i = 0; i < atoms.Count; i++)
            {
                var a = atoms[i];
                var pt = projected[i].Pt;
                for (int j = i + 1; j < Math.Min(atoms.Count, i + 12); j++)
                {
                    var b = atoms[j];
                    float distSq = (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z);
                    if (distSq < 4.0f)
                        RenderCanvas.Children.Add(new Line { X1 = pt.X, Y1 = pt.Y, X2 = projected[j].Pt.X, Y2 = projected[j].Pt.Y, Stroke = Brushes.DimGray, StrokeThickness = 2 });
                }
                if (a.AtomName == "CA")
                {
                    if (prevCa.HasValue)
                        RenderCanvas.Children.Add(new Line { X1 = prevCa.Value.X, Y1 = prevCa.Value.Y, X2 = pt.X, Y2 = pt.Y, Stroke = AlphaFoldConfidenceBrush(a.BFactor), StrokeThickness = solid ? 5.0 : 2.5 });
                    prevCa = pt;
                }
            }

            // Painter's algorithm: draw atoms back-to-front by Z with radial 3D sphere shading
            foreach (var (idx, pt, _) in projected.OrderBy(p => p.Z))
            {
                var a = atoms[idx];
                Color baseCol = AlphaFoldConfidenceColor(a.BFactor);
                double rad = solid ? (a.AtomName == "CA" ? 11 : 7.5) : (a.AtomName == "CA" ? 6 : 4);
                Brush fill = solid
                    ? new RadialGradientBrush(Colors.White, baseCol) { GradientOrigin = new Point(0.3, 0.3), Center = new Point(0.35, 0.35), RadiusX = 0.65, RadiusY = 0.65 }
                    : new SolidColorBrush(baseCol);

                var sphere = new Ellipse { Width = rad * 2, Height = rad * 2, Fill = fill, ToolTip = $"{a.ResName}{a.ResSeq} ({a.AtomName}) pLDDT={a.BFactor:F1}" };
                Canvas.SetLeft(sphere, pt.X - rad); Canvas.SetTop(sphere, pt.Y - rad);
                RenderCanvas.Children.Add(sphere);

                if (a.AtomName == "CA" && ChkShowLabels.IsChecked == true)
                {
                    var tb = new TextBlock { Text = $"{a.ResName}{a.ResSeq}", Foreground = Brushes.White, FontSize = 9, FontWeight = FontWeights.Bold };
                    Canvas.SetLeft(tb, pt.X + rad + 2); Canvas.SetTop(tb, pt.Y - 6);
                    RenderCanvas.Children.Add(tb);
                }
            }

            if (ChkShowLabels.IsChecked == true)
                DrawAlphaFoldLegend(780, 40);
        }
        else
        {
            // .obj ASCII mesh (supports both Solid 3D shaded faces via Painter's algorithm + Wireframe)
            var verts = new List<(double X, double Y, double Z)>();
            var faces = new List<int[]>();
            foreach (string line in File.ReadLines(_currentPath).Take(5000))
            {
                var p = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (p.Length >= 4 && p[0] == "v")
                    verts.Add((double.Parse(p[1], CultureInfo.InvariantCulture), double.Parse(p[2], CultureInfo.InvariantCulture), double.Parse(p[3], CultureInfo.InvariantCulture)));
                else if (p.Length >= 3 && p[0] == "f")
                    faces.Add(p.Skip(1).Select(t => int.Parse(t.Split('/')[0]) - 1).ToArray());
            }
            if (verts.Count == 0) { DrawCenteredMessage("No vertices in .obj file."); return; }
            double scale = 160;
            var proj = verts.Select(v => Project3DWithDepth(v.X * scale, -v.Y * scale, v.Z * scale, yaw, pitch, cx, cy)).ToList();
            bool solid = ChkSolid3D.IsChecked == true;

            if (solid && faces.Count > 0)
            {
                // Painter's algorithm + Lambertian directional shading
                var sortedFaces = faces
                    .Where(f => f.All(idx => idx >= 0 && idx < proj.Count))
                    .Select(f => (Face: f, AvgZ: f.Average(idx => proj[idx].Z)))
                    .OrderBy(x => x.AvgZ);

                foreach (var (f, _) in sortedFaces)
                {
                    var p0 = verts[f[0]]; var p1 = verts[f[1]]; var p2 = verts[f[2]];
                    double ux = p1.X - p0.X, uy = p1.Y - p0.Y, uz = p1.Z - p0.Z;
                    double vx = p2.X - p0.X, vy = p2.Y - p0.Y, vz = p2.Z - p0.Z;
                    double nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx;
                    double nLen = Math.Max(1e-6, Math.Sqrt(nx * nx + ny * ny + nz * nz));
                    double light = Math.Clamp(Math.Abs((nx * 0.4 + ny * 0.6 + nz * 0.7) / nLen), 0.25, 1.0);

                    var poly = new Polygon
                    {
                        Points = new PointCollection(f.Select(idx => proj[idx].Pt)),
                        Fill = new SolidColorBrush(Color.FromRgb((byte)(40 * light), (byte)(140 * light), (byte)(235 * light))),
                        Stroke = Brushes.LightSkyBlue,
                        StrokeThickness = 0.8
                    };
                    RenderCanvas.Children.Add(poly);
                }
            }
            else
            {
                foreach (var f in faces)
                {
                    for (int i = 0; i < f.Length; i++)
                    {
                        int a = f[i], b = f[(i + 1) % f.Length];
                        if (a >= 0 && a < proj.Count && b >= 0 && b < proj.Count)
                            RenderCanvas.Children.Add(new Line { X1 = proj[a].Pt.X, Y1 = proj[a].Pt.Y, X2 = proj[b].Pt.X, Y2 = proj[b].Pt.Y, Stroke = Brushes.LightSkyBlue, StrokeThickness = 1.5 });
                    }
                }
                foreach (var (pt, _) in proj) DrawDot(pt, 3.5, Brushes.Gold, null);
            }
        }
    }

    private void RenderGraph()
    {
        var edges = new List<(string Src, string Dst)>();
        var nodes = new Dictionary<string, string>(); // id -> label
        string ext = System.IO.Path.GetExtension(_currentPath).ToLowerInvariant();

        if (_page is not null && _page.Columns.Any(c => c.Name == "Row") && _page.Columns.Any(c => c.Name == "Col"))
        {
            foreach (var r in _page.Rows.Take(80))
            {
                string s = $"r{r[1]}", d = $"c{r[2]}";
                nodes[s] = s; nodes[d] = d; edges.Add((s, d));
            }
        }
        else if (File.Exists(_currentPath))
        {
            string text = File.ReadAllText(_currentPath);
            if (ext == ".gml")
            {
                foreach (Match nm in Regex.Matches(text, @"node\s*\[([^\]]+)\]", RegexOptions.Singleline))
                {
                    string block = nm.Groups[1].Value;
                    string id = Regex.Match(block, @"id\s+([^\s\]]+)").Groups[1].Value;
                    string lbl = Regex.Match(block, @"label\s+""([^""]+)""").Groups[1].Value;
                    if (!string.IsNullOrEmpty(id)) nodes[id] = string.IsNullOrEmpty(lbl) ? id : lbl;
                }
                foreach (Match em in Regex.Matches(text, @"edge\s*\[([^\]]+)\]", RegexOptions.Singleline))
                {
                    string block = em.Groups[1].Value;
                    string src = Regex.Match(block, @"source\s+([^\s\]]+)").Groups[1].Value;
                    string dst = Regex.Match(block, @"target\s+([^\s\]]+)").Groups[1].Value;
                    if (!string.IsNullOrEmpty(src) && !string.IsNullOrEmpty(dst))
                    {
                        nodes.TryAdd(src, src); nodes.TryAdd(dst, dst);
                        edges.Add((src, dst));
                    }
                }
            }
            else if (ext is ".graphml" or ".gexf")
            {
                var doc = XDocument.Parse(text);
                foreach (var n in doc.Descendants().Where(x => x.Name.LocalName.Equals("node", StringComparison.OrdinalIgnoreCase)))
                {
                    string id = n.Attribute("id")?.Value ?? "";
                    string lbl = n.Attribute("label")?.Value ?? id;
                    if (!string.IsNullOrEmpty(id)) nodes[id] = lbl;
                }
                foreach (var e in doc.Descendants().Where(x => x.Name.LocalName.Equals("edge", StringComparison.OrdinalIgnoreCase)))
                {
                    string s = e.Attribute("source")?.Value ?? "";
                    string d = e.Attribute("target")?.Value ?? "";
                    if (!string.IsNullOrEmpty(s) && !string.IsNullOrEmpty(d))
                    {
                        nodes.TryAdd(s, s); nodes.TryAdd(d, d);
                        edges.Add((s, d));
                    }
                }
            }
            else if (ext == ".cyjs")
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("elements", out var els))
                {
                    if (els.TryGetProperty("nodes", out var nArr))
                        foreach (var n in nArr.EnumerateArray())
                        {
                            string id = n.GetProperty("data").GetProperty("id").GetString() ?? "";
                            if (!string.IsNullOrEmpty(id)) nodes[id] = id;
                        }
                    if (els.TryGetProperty("edges", out var eArr))
                        foreach (var e in eArr.EnumerateArray())
                        {
                            var d = e.GetProperty("data");
                            string s = d.GetProperty("source").GetString() ?? "";
                            string t = d.GetProperty("target").GetString() ?? "";
                            if (!string.IsNullOrEmpty(s) && !string.IsNullOrEmpty(t)) edges.Add((s, t));
                        }
                }
            }
            else
            {
                foreach (Match m in Regex.Matches(text, @"([A-Za-z0-9_]+)\s*(?:->|--)\s*([A-Za-z0-9_]+)"))
                {
                    string s = m.Groups[1].Value, d = m.Groups[2].Value;
                    nodes.TryAdd(s, s); nodes.TryAdd(d, d);
                    edges.Add((s, d));
                    if (edges.Count >= 100) break;
                }
            }
        }

        if (nodes.Count == 0) { DrawCenteredMessage("No graph nodes/edges found to visualize."); return; }

        var nodeList = nodes.Keys.Take(60).ToList();
        var pos = new Dictionary<string, Point>();
        double cx = 480, cy = 280, rad = Math.Min(230, 60 + nodeList.Count * 16);
        for (int i = 0; i < nodeList.Count; i++)
        {
            double ang = 2 * Math.PI * i / nodeList.Count;
            pos[nodeList[i]] = new Point(cx + rad * Math.Cos(ang), cy + rad * Math.Sin(ang));
        }

        foreach (var (s, d) in edges)
        {
            if (pos.TryGetValue(s, out var p1) && pos.TryGetValue(d, out var p2))
            {
                RenderCanvas.Children.Add(new Line { X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y, Stroke = new SolidColorBrush(Color.FromArgb(180, 96, 165, 250)), StrokeThickness = 1.8 });
                // Draw midpoint arrowhead
                double mx = (p1.X + p2.X) / 2, my = (p1.Y + p2.Y) / 2;
                double ang = Math.Atan2(p2.Y - p1.Y, p2.X - p1.X);
                var arrow = new Polygon
                {
                    Fill = Brushes.SkyBlue,
                    Points = new PointCollection
                    {
                        new Point(mx + 6 * Math.Cos(ang), my + 6 * Math.Sin(ang)),
                        new Point(mx - 5 * Math.Cos(ang - 0.5), my - 5 * Math.Sin(ang - 0.5)),
                        new Point(mx - 5 * Math.Cos(ang + 0.5), my - 5 * Math.Sin(ang + 0.5))
                    }
                };
                RenderCanvas.Children.Add(arrow);
            }
        }

        foreach (var id in nodeList)
        {
            var p = pos[id];
            var box = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(30, 58, 138)),
                BorderBrush = Brushes.SkyBlue,
                BorderThickness = new Thickness(1.2),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(10, 4, 10, 4),
                Child = new TextBlock { Text = nodes[id], Foreground = Brushes.White, FontSize = 11, FontFamily = new FontFamily("Consolas"), FontWeight = FontWeights.SemiBold }
            };
            Canvas.SetLeft(box, p.X - 28);
            Canvas.SetTop(box, p.Y - 13);
            RenderCanvas.Children.Add(box);
        }
    }

    private void RenderGeoJson(string path)
    {
        var shapes = new List<(List<Point> Pts, bool IsPoly, string? Label)>();
        using var doc = JsonDocument.Parse(File.ReadAllText(path));

        void WalkGeo(JsonElement el, string? lbl)
        {
            if (el.ValueKind != JsonValueKind.Object) return;
            if (el.TryGetProperty("features", out var feats))
            {
                foreach (var f in feats.EnumerateArray()) WalkGeo(f, null);
                return;
            }
            if (el.TryGetProperty("geometry", out var geom))
            {
                string? name = el.TryGetProperty("properties", out var props) && props.TryGetProperty("name", out var n) ? n.GetString() : lbl;
                WalkGeo(geom, name);
                return;
            }
            if (el.TryGetProperty("type", out var tEl) && el.TryGetProperty("coordinates", out var coords))
            {
                string type = tEl.GetString() ?? "";
                if (type == "Point")
                    shapes.Add((new List<Point> { new(coords[0].GetDouble(), coords[1].GetDouble()) }, false, lbl));
                else if (type == "LineString")
                    shapes.Add((coords.EnumerateArray().Select(c => new Point(c[0].GetDouble(), c[1].GetDouble())).ToList(), false, lbl));
                else if (type == "Polygon")
                    foreach (var ring in coords.EnumerateArray())
                        shapes.Add((ring.EnumerateArray().Select(c => new Point(c[0].GetDouble(), c[1].GetDouble())).ToList(), true, lbl));
                else if (type == "MultiPolygon")
                    foreach (var poly in coords.EnumerateArray())
                        foreach (var ring in poly.EnumerateArray())
                            shapes.Add((ring.EnumerateArray().Select(c => new Point(c[0].GetDouble(), c[1].GetDouble())).ToList(), true, lbl));
            }
        }

        WalkGeo(doc.RootElement, null);
        DrawGeoShapes(shapes, "GeoJSON");
    }

    private void RenderKml(string path)
    {
        var shapes = new List<(List<Point> Pts, bool IsPoly, string? Label)>();
        var doc = XDocument.Load(path);
        foreach (var pm in doc.Descendants().Where(x => x.Name.LocalName == "Placemark"))
        {
            string? name = pm.Elements().FirstOrDefault(x => x.Name.LocalName == "name")?.Value;
            foreach (var coordEl in pm.Descendants().Where(x => x.Name.LocalName == "coordinates"))
            {
                var pts = new List<Point>();
                foreach (string tok in coordEl.Value.Split(new[] { ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var xy = tok.Split(',');
                    if (xy.Length >= 2 &&
                        double.TryParse(xy[0], NumberStyles.Any, CultureInfo.InvariantCulture, out double x) &&
                        double.TryParse(xy[1], NumberStyles.Any, CultureInfo.InvariantCulture, out double y))
                        pts.Add(new Point(x, y));
                }
                if (pts.Count > 0)
                {
                    bool isPoly = coordEl.Ancestors().Any(a => a.Name.LocalName == "Polygon");
                    shapes.Add((pts, isPoly, name));
                }
            }
        }
        DrawGeoShapes(shapes, "KML");
    }

    private void RenderShapefile(string path)
    {
        var shapes = new List<(List<Point> Pts, bool IsPoly, string? Label)>();
        byte[] data = File.ReadAllBytes(path);
        if (data.Length < 100) { DrawCenteredMessage("Invalid Shapefile."); return; }

        double hXmin = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(36, 8));
        double hYmin = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(44, 8));
        double hXmax = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(52, 8));
        double hYmax = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(60, 8));

        int pos = 100;
        while (pos + 12 <= data.Length && shapes.Count < 2000)
        {
            int recNum = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(pos, 4));
            int words = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(pos + 4, 4));
            int recStart = pos + 8;
            int recLen = words * 2;
            if (recStart + 4 > data.Length) break;
            int st = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(recStart, 4));

            if (st == 1 && recStart + 20 <= data.Length) // Point
            {
                double x = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(recStart + 4, 8));
                double y = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(recStart + 12, 8));
                shapes.Add((new List<Point> { new(x, y) }, false, $"#{recNum}"));
            }
            else if ((st is 3 or 5) && recStart + 44 <= data.Length) // PolyLine / Polygon
            {
                int numParts = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(recStart + 36, 4));
                int numPts = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(recStart + 40, 4));
                int ptsOffset = recStart + 44 + numParts * 4;
                if (ptsOffset + numPts * 16 <= data.Length && numPts > 0)
                {
                    var pts = new List<Point>(numPts);
                    for (int i = 0; i < numPts; i++)
                    {
                        double x = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(ptsOffset + i * 16, 8));
                        double y = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(ptsOffset + i * 16 + 8, 8));
                        pts.Add(new Point(x, y));
                    }
                    shapes.Add((pts, st == 5, $"#{recNum}"));
                }
            }
            pos += 8 + Math.Max(4, recLen);
        }

        if (shapes.Count == 0)
        {
            // Fallback: draw Shapefile Bounding Box if records have no geometry payload
            shapes.Add((new List<Point> { new(hXmin, hYmin), new(hXmax, hYmin), new(hXmax, hYmax), new(hXmin, hYmax) }, true, "SHP BBox"));
        }
        DrawGeoShapes(shapes, "Shapefile");
    }

    private void DrawGeoShapes(List<(List<Point> Pts, bool IsPoly, string? Label)> shapes, string kind)
    {
        var all = shapes.SelectMany(s => s.Pts).ToList();
        if (all.Count == 0) { DrawCenteredMessage($"No coordinates found in {kind}."); return; }

        double minX = all.Min(p => p.X), maxX = all.Max(p => p.X);
        double minY = all.Min(p => p.Y), maxY = all.Max(p => p.Y);
        double spanX = Math.Max(1e-6, maxX - minX), spanY = Math.Max(1e-6, maxY - minY);
        double scale = Math.Min(680 / spanX, 400 / spanY);

        Point ToCanvas(Point p) => all.Count == 1
            ? new Point(480, 260)
            : new Point(120 + (p.X - minX) * scale, 470 - (p.Y - minY) * scale);

        foreach (var (pts, isPoly, lbl) in shapes)
        {
            if (pts.Count == 1)
            {
                DrawDot(ToCanvas(pts[0]), 6, Brushes.Gold, $"{lbl} ({pts[0].X:G5}, {pts[0].Y:G5})");
            }
            else if (isPoly)
            {
                RenderCanvas.Children.Add(new Polygon
                {
                    Stroke = Brushes.Cyan,
                    StrokeThickness = 2,
                    Fill = new SolidColorBrush(Color.FromArgb(60, 56, 189, 248)),
                    Points = new PointCollection(pts.Select(ToCanvas))
                });
                if (!string.IsNullOrEmpty(lbl)) DrawDot(ToCanvas(pts[0]), 4, Brushes.Gold, lbl);
            }
            else
            {
                RenderCanvas.Children.Add(new Polyline
                {
                    Stroke = Brushes.MediumSpringGreen,
                    StrokeThickness = 2,
                    Points = new PointCollection(pts.Select(ToCanvas))
                });
                if (!string.IsNullOrEmpty(lbl)) DrawDot(ToCanvas(pts[0]), 4, Brushes.Gold, lbl);
            }
        }
    }

    private void RenderCsvTsvVisual()
    {
        if (_page is null || _page.Rows.Count == 0)
        {
            DrawCenteredMessage("No rows loaded for visual chart.");
            return;
        }

        // If edge-list (src, dst, ...), render as Graph!
        var colNames = _page.Columns.Select(c => c.Name.ToLowerInvariant()).ToList();
        int srcIdx = colNames.FindIndex(c => c is "src" or "source" or "from");
        int dstIdx = colNames.FindIndex(c => c is "dst" or "target" or "to");
        if (srcIdx >= 0 && dstIdx >= 0)
        {
            var edges = new List<(string S, string D)>();
            var nodes = new HashSet<string>();
            foreach (var r in _page.Rows.Take(80))
            {
                string s = r[srcIdx]?.ToString() ?? "";
                string d = r[dstIdx]?.ToString() ?? "";
                if (!string.IsNullOrEmpty(s) && !string.IsNullOrEmpty(d))
                {
                    nodes.Add(s); nodes.Add(d); edges.Add((s, d));
                }
            }
            var nodeList = nodes.ToList();
            var pos = new Dictionary<string, Point>();
            double cx = 480, cy = 280, rad = Math.Min(220, 60 + nodeList.Count * 22);
            for (int i = 0; i < nodeList.Count; i++)
            {
                double a = 2 * Math.PI * i / nodeList.Count;
                pos[nodeList[i]] = new Point(cx + rad * Math.Cos(a), cy + rad * Math.Sin(a));
            }
            foreach (var (s, d) in edges)
                RenderCanvas.Children.Add(new Line { X1 = pos[s].X, Y1 = pos[s].Y, X2 = pos[d].X, Y2 = pos[d].Y, Stroke = Brushes.SkyBlue, StrokeThickness = 2 });
            foreach (var n in nodeList) DrawDot(pos[n], 7, Brushes.Gold, n);
            return;
        }

        // Otherwise render bar chart of first numeric column
        int numCol = -1;
        for (int c = 1; c < _page.Columns.Count; c++)
            if (double.TryParse(_page.Rows[0][c]?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out _)) { numCol = c; break; }

        if (numCol < 0) { DrawCenteredMessage("No numeric columns found to chart."); return; }

        var vals = _page.Rows.Take(40).Select(r => double.TryParse(r[numCol]?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double v) ? v : 0).ToList();
        double maxV = Math.Max(1e-6, vals.Max(Math.Abs));
        double barW = Math.Max(10, Math.Min(36, 800.0 / vals.Count));

        for (int i = 0; i < vals.Count; i++)
        {
            double h = (Math.Abs(vals[i]) / maxV) * 300;
            var rect = new Rectangle { Width = barW - 3, Height = h, Fill = vals[i] >= 0 ? Brushes.CornflowerBlue : Brushes.IndianRed };
            Canvas.SetLeft(rect, 60 + i * barW);
            Canvas.SetTop(rect, 380 - h);
            RenderCanvas.Children.Add(rect);
        }
    }

    private void RenderWkt(string path)
    {
        string text = File.ReadAllText(path);
        var polys = new List<List<Point>>();
        foreach (Match m in Regex.Matches(text, @"\(\s*([-\d.,\s]+)\s*\)"))
        {
            var pts = new List<Point>();
            foreach (string pair in m.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var xy = pair.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (xy.Length >= 2 &&
                    double.TryParse(xy[0], NumberStyles.Any, CultureInfo.InvariantCulture, out double x) &&
                    double.TryParse(xy[1], NumberStyles.Any, CultureInfo.InvariantCulture, out double y))
                {
                    pts.Add(new Point(x, y));
                }
            }
            if (pts.Count > 0) polys.Add(pts);
        }
        if (polys.Count == 0) { DrawCenteredMessage("No WKT coordinates found."); return; }

        var allPts = polys.SelectMany(p => p).ToList();
        double minX = allPts.Min(p => p.X), maxX = allPts.Max(p => p.X);
        double minY = allPts.Min(p => p.Y), maxY = allPts.Max(p => p.Y);
        double spanX = Math.Max(1e-6, maxX - minX), spanY = Math.Max(1e-6, maxY - minY);
        double scale = Math.Min(700 / spanX, 420 / spanY);

        foreach (var ring in polys)
        {
            var pg = new Polygon
            {
                Stroke = Brushes.Cyan,
                StrokeThickness = 2,
                Fill = new SolidColorBrush(Color.FromArgb(60, 56, 189, 248)),
                Points = new PointCollection(ring.Select(p => new Point(100 + (p.X - minX) * scale, 480 - (p.Y - minY) * scale)))
            };
            RenderCanvas.Children.Add(pg);
            foreach (var p in ring)
            {
                var sp = new Point(100 + (p.X - minX) * scale, 480 - (p.Y - minY) * scale);
                string? lbl = ChkShowLabels.IsChecked == true ? $"({p.X:G4},{p.Y:G4})" : null;
                DrawDot(sp, 3.5, Brushes.Gold, lbl);
            }
        }
    }

    private void RenderEmbeddings()
    {
        RenderCanvas.Children.Clear();
        var vecs = LoadEmbeddingVectors(maxVectors: 200);
        if (vecs.Count == 0) { DrawCenteredMessage("No embedding vectors loaded."); return; }

        int mode = CmbEmbedMode.SelectedIndex;
        Panel2D3D.Visibility = mode == 1 ? Visibility.Visible : Visibility.Collapsed;
        if (mode == 1 && Rb3D.IsChecked != true) Rb3D.IsChecked = true;

        int dims = vecs[0].Vec.Length;
        switch (mode)
        {
            case 0: // PCA 2D
            case 1: // PCA 3D
            {
                int k = mode == 1 ? 3 : 2;
                var proj = ComputePca(vecs.Select(v => v.Vec).ToList(), k);
                double yaw = SldYaw.Value * Math.PI / 180.0;
                double pitch = SldPitch.Value * Math.PI / 180.0;

                double minX = proj.Min(p => p[0]), maxX = proj.Max(p => p[0]);
                double minY = proj.Min(p => p[1]), maxY = proj.Max(p => p[1]);
                double scaleX = 650 / Math.Max(1e-6, maxX - minX);
                double scaleY = 380 / Math.Max(1e-6, maxY - minY);

                for (int i = 0; i < vecs.Count; i++)
                {
                    Point pt;
                    if (mode == 1)
                    {
                        double x = (proj[i][0] - (minX + maxX) / 2) * scaleX * 0.6;
                        double y = (proj[i][1] - (minY + maxY) / 2) * scaleY * 0.6;
                        double z = (proj[i][2]) * Math.Min(scaleX, scaleY) * 0.6;
                        pt = Project3D(x, y, z, yaw, pitch, 500, 280);
                    }
                    else
                    {
                        pt = new Point(120 + (proj[i][0] - minX) * scaleX, 460 - (proj[i][1] - minY) * scaleY);
                    }
                    DrawDot(pt, 5, Brushes.DeepSkyBlue, vecs[i].Label);
                }
                break;
            }
            case 2: // Parallel Coordinates
            {
                int showDims = Math.Min(dims, 24);
                double x0 = 60, w = 900, yTop = 80, h = 360;
                double minV = vecs.SelectMany(v => v.Vec.Take(showDims)).Min();
                double maxV = vecs.SelectMany(v => v.Vec.Take(showDims)).Max();
                double span = Math.Max(1e-6, maxV - minV);

                for (int d = 0; d < showDims; d++)
                {
                    double x = x0 + (d / (double)Math.Max(1, showDims - 1)) * w;
                    RenderCanvas.Children.Add(new Line { X1 = x, Y1 = yTop, X2 = x, Y2 = yTop + h, Stroke = Brushes.DimGray, StrokeThickness = 1 });
                    var lbl = new TextBlock { Text = $"d{d}", Foreground = Brushes.LightGray, FontSize = 10 };
                    Canvas.SetLeft(lbl, x - 8); Canvas.SetTop(lbl, yTop + h + 6);
                    RenderCanvas.Children.Add(lbl);
                }

                var palette = new[] { Brushes.Cyan, Brushes.Gold, Brushes.MediumSpringGreen, Brushes.Salmon, Brushes.Violet };
                for (int i = 0; i < Math.Min(vecs.Count, 50); i++)
                {
                    var poly = new Polyline { Stroke = palette[i % palette.Length], StrokeThickness = 1.8 };
                    for (int d = 0; d < showDims; d++)
                    {
                        double x = x0 + (d / (double)Math.Max(1, showDims - 1)) * w;
                        double y = yTop + h - ((vecs[i].Vec[d] - minV) / span) * h;
                        poly.Points.Add(new Point(x, y));
                    }
                    RenderCanvas.Children.Add(poly);
                }
                break;
            }
            case 3: // Heatmap
            {
                int showRows = Math.Min(vecs.Count, 40), showCols = Math.Min(dims, 48);
                double cellW = Math.Max(10, Math.Min(32, 850.0 / showCols));
                double cellH = Math.Max(12, Math.Min(24, 420.0 / showRows));
                double minV = vecs.Take(showRows).SelectMany(v => v.Vec.Take(showCols)).Min();
                double maxV = vecs.Take(showRows).SelectMany(v => v.Vec.Take(showCols)).Max();
                double span = Math.Max(1e-6, maxV - minV);

                for (int r = 0; r < showRows; r++)
                {
                    var lbl = new TextBlock { Text = vecs[r].Label, Foreground = Brushes.LightGray, FontSize = 10, FontFamily = new FontFamily("Consolas") };
                    Canvas.SetLeft(lbl, 12); Canvas.SetTop(lbl, 40 + r * cellH);
                    RenderCanvas.Children.Add(lbl);

                    for (int c = 0; c < showCols; c++)
                    {
                        double t = (vecs[r].Vec[c] - minV) / span; // 0..1
                        byte red = (byte)(t * 255);
                        byte blue = (byte)((1 - t) * 255);
                        var rect = new Rectangle { Width = cellW - 1, Height = cellH - 1, Fill = new SolidColorBrush(Color.FromRgb(red, 50, blue)) };
                        Canvas.SetLeft(rect, 110 + c * cellW); Canvas.SetTop(rect, 40 + r * cellH);
                        RenderCanvas.Children.Add(rect);
                    }
                }
                break;
            }
            case 4: // Cosine Similarity Network
            {
                double thresh = SldSimThresh.Value;
                int n = Math.Min(vecs.Count, 50);
                double cx = 480, cy = 280, rad = Math.Min(220, 60 + n * 14);
                var pos = Enumerable.Range(0, n).Select(i =>
                {
                    double a = 2 * Math.PI * i / n;
                    return new Point(cx + rad * Math.Cos(a), cy + rad * Math.Sin(a));
                }).ToList();

                for (int i = 0; i < n; i++)
                {
                    for (int j = i + 1; j < n; j++)
                    {
                        float sim = MappedFileWindow.CosineSimilaritySimd(vecs[i].Vec, vecs[j].Vec);
                        if (sim >= thresh)
                            RenderCanvas.Children.Add(new Line { X1 = pos[i].X, Y1 = pos[i].Y, X2 = pos[j].X, Y2 = pos[j].Y, Stroke = Brushes.MediumSpringGreen, StrokeThickness = 1 + sim * 2 });
                    }
                }
                for (int i = 0; i < n; i++) DrawDot(pos[i], 6, Brushes.Gold, vecs[i].Label);
                break;
            }
        }
    }

    private List<(string Label, float[] Vec)> LoadEmbeddingVectors(int maxVectors)
    {
        var res = new List<(string, float[])>();
        string ext = System.IO.Path.GetExtension(_currentPath).ToLowerInvariant();
        if (ext == ".vec" && File.Exists(_currentPath))
        {
            foreach (string line in File.ReadLines(_currentPath).Take(maxVectors + 1))
            {
                var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3) continue;
                var vals = new List<float>();
                for (int i = 1; i < parts.Length; i++)
                    if (float.TryParse(parts[i], NumberStyles.Any, CultureInfo.InvariantCulture, out float f)) vals.Add(f);
                if (vals.Count >= 2) res.Add((parts[0], vals.ToArray()));
            }
        }
        else if (_page is not null)
        {
            foreach (var row in _page.Rows.Take(maxVectors))
            {
                var vals = new List<float>();
                for (int c = 1; c < row.Length; c++)
                    if (float.TryParse(row[c]?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out float f)) vals.Add(f);
                if (vals.Count >= 2) res.Add(($"v{row[0]}", vals.ToArray()));
            }
        }
        return res;
    }

    private void RenderBinaryHeatmap(string path)
    {
        if (!File.Exists(path)) return;
        byte[] buf = new byte[4096];
        int read;
        using (var fs = File.OpenRead(path))
            read = fs.Read(buf, 0, buf.Length);

        int cols = 64, rows = Math.Max(1, (read + cols - 1) / cols);
        double cell = 8, ox = 70, oy = 50;

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int idx = r * cols + c;
                if (idx >= read) break;
                byte b = buf[idx];
                var rect = new Rectangle
                {
                    Width = cell - 1,
                    Height = cell - 1,
                    Fill = new SolidColorBrush(Color.FromRgb(b, (byte)(b / 2), (byte)(255 - b))),
                    ToolTip = $"0x{idx:X4}: 0x{b:X2} ({b})"
                };
                Canvas.SetLeft(rect, ox + c * cell); Canvas.SetTop(rect, oy + r * cell);
                RenderCanvas.Children.Add(rect);
            }
        }

        if (ChkShowLabels.IsChecked == true && _session is not null)
        {
            var tb = new TextBlock
            {
                Text = $"{_session.Summary.FormatName}\n{_session.Summary.SummaryText}\nShowing first {read:N0} bytes as 64x{rows} entropy heatmap",
                Foreground = Brushes.LightSkyBlue,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12
            };
            Canvas.SetLeft(tb, ox + cols * cell + 24); Canvas.SetTop(tb, oy);
            RenderCanvas.Children.Add(tb);
        }
    }

    private static Color AlphaFoldConfidenceColor(float plddt) => plddt switch
    {
        >= 90f => Color.FromRgb(0, 83, 214),    // Very High (#0053D6)
        >= 70f => Color.FromRgb(101, 203, 243), // Confident (#65CBF3)
        >= 50f => Color.FromRgb(255, 219, 19),  // Low (#FFDB13)
        _ => Color.FromRgb(255, 125, 69)        // Very Low (#FF7D45)
    };

    private static Brush AlphaFoldConfidenceBrush(float plddt) => new SolidColorBrush(AlphaFoldConfidenceColor(plddt));

    private void DrawAlphaFoldLegend(double x, double y)
    {
        var items = new[] { ("Very High (pLDDT > 90)", 95f), ("Confident (70-90)", 80f), ("Low (50-70)", 60f), ("Very Low (< 50)", 30f) };
        for (int i = 0; i < items.Length; i++)
        {
            var r = new Rectangle { Width = 12, Height = 12, Fill = AlphaFoldConfidenceBrush(items[i].Item2) };
            Canvas.SetLeft(r, x); Canvas.SetTop(r, y + i * 20);
            RenderCanvas.Children.Add(r);
            var tb = new TextBlock { Text = items[i].Item1, Foreground = Brushes.LightGray, FontSize = 10, FontFamily = new FontFamily("Consolas") };
            Canvas.SetLeft(tb, x + 18); Canvas.SetTop(tb, y + i * 20 - 1);
            RenderCanvas.Children.Add(tb);
        }
    }

    private static (Point Pt, double Z) Project3DWithDepth(double x, double y, double z, double yaw, double pitch, double cx, double cy)
    {
        double x1 = x * Math.Cos(yaw) - z * Math.Sin(yaw);
        double z1 = x * Math.Sin(yaw) + z * Math.Cos(yaw);
        double y2 = y * Math.Cos(pitch) - z1 * Math.Sin(pitch);
        double z2 = y * Math.Sin(pitch) + z1 * Math.Cos(pitch);
        return (new Point(cx + x1, cy + y2), z2);
    }

    private static List<double[]> ComputePca(List<float[]> vectors, int components)
    {
        int n = vectors.Count;
        int d = vectors[0].Length;
        double[] mean = new double[d];
        foreach (var v in vectors)
            for (int j = 0; j < d; j++) mean[j] += v[j] / (double)n;

        double[][] centered = vectors.Select(v => Enumerable.Range(0, d).Select(j => (double)v[j] - mean[j]).ToArray()).ToArray();
        var basis = new List<double[]>();

        for (int c = 0; c < components; c++)
        {
            double[] w = Enumerable.Range(0, d).Select(j => Math.Sin(j + c + 1.0)).ToArray();
            Normalize(w);
            for (int iter = 0; iter < 15; iter++)
            {
                double[] next = new double[d];
                for (int i = 0; i < n; i++)
                {
                    double dot = 0;
                    for (int j = 0; j < d; j++) dot += centered[i][j] * w[j];
                    for (int j = 0; j < d; j++) next[j] += dot * centered[i][j];
                }
                foreach (var prev in basis)
                {
                    double proj = 0;
                    for (int j = 0; j < d; j++) proj += next[j] * prev[j];
                    for (int j = 0; j < d; j++) next[j] -= proj * prev[j];
                }
                Normalize(next);
                w = next;
            }
            basis.Add(w);
        }

        return centered.Select(row => basis.Select(b => Enumerable.Range(0, d).Sum(j => row[j] * b[j])).ToArray()).ToList();
    }

    private static void Normalize(double[] v)
    {
        double norm = Math.Sqrt(v.Sum(x => x * x));
        if (norm > 1e-12) for (int i = 0; i < v.Length; i++) v[i] /= norm;
    }

    private void CmbEmbedMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && _session is not null) RenderEmbeddings();
    }

    private void SldSimThresh_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtSimVal is not null) TxtSimVal.Text = e.NewValue.ToString("F2");
        if (IsLoaded && _session is not null && CmbEmbedMode.SelectedIndex == 4) RenderEmbeddings();
    }

    private string ExtractFirstDnaSequence()
    {
        if (_page is not null && _page.Rows.Count > 0)
        {
            string s = _page.Rows[0].LastOrDefault()?.ToString() ?? "";
            if (s.Length > 0 && s.All(c => "ACGTUNacgtun.".Contains(c))) return s.TrimEnd('.');
        }
        if (File.Exists(_currentPath))
        {
            foreach (string line in File.ReadLines(_currentPath).Take(10))
                if (!line.StartsWith('>') && !line.StartsWith('@') && !line.StartsWith('+') && line.Trim().Length > 4)
                    return line.Trim();
        }
        return "";
    }

    private static char Complement(char b) => b switch { 'A' => 'T', 'T' => 'A', 'G' => 'C', 'C' => 'G', _ => 'N' };
    private static Brush BaseBrush(char b) => b switch { 'A' => Brushes.MediumSeaGreen, 'T' => Brushes.IndianRed, 'G' => Brushes.Goldenrod, 'C' => Brushes.CornflowerBlue, _ => Brushes.Gray };

    private void DrawBaseBox(double x, double y, char b)
    {
        var box = new Border { Width = 20, Height = 22, CornerRadius = new CornerRadius(3), Background = BaseBrush(b), Child = new TextBlock { Text = b.ToString(), Foreground = Brushes.White, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
        Canvas.SetLeft(box, x); Canvas.SetTop(box, y);
        RenderCanvas.Children.Add(box);
    }

    private void DrawDot(Point pt, double r, Brush fill, string? label)
    {
        var el = new Ellipse { Width = r * 2, Height = r * 2, Fill = fill };
        Canvas.SetLeft(el, pt.X - r); Canvas.SetTop(el, pt.Y - r);
        RenderCanvas.Children.Add(el);
        if (!string.IsNullOrEmpty(label) && ChkShowLabels.IsChecked == true)
        {
            var tb = new TextBlock { Text = label, Foreground = Brushes.White, FontSize = 9, FontWeight = FontWeights.Bold };
            Canvas.SetLeft(tb, pt.X + r + 2); Canvas.SetTop(tb, pt.Y - 6);
            RenderCanvas.Children.Add(tb);
        }
    }

    private void DrawCoordinateGrid(double width, double height, string xLabel, string yLabel)
    {
        var gridBrush = new SolidColorBrush(Color.FromArgb(35, 148, 163, 184));
        for (double x = 60; x <= width; x += 80)
        {
            RenderCanvas.Children.Add(new Line { X1 = x, Y1 = 20, X2 = x, Y2 = height - 30, Stroke = gridBrush, StrokeThickness = 1, Tag = "grid" });
            var tb = new TextBlock { Text = ((int)x).ToString(), Foreground = Brushes.Gray, FontSize = 9, Tag = "grid" };
            Canvas.SetLeft(tb, x - 8); Canvas.SetTop(tb, height - 24);
            RenderCanvas.Children.Add(tb);
        }
        for (double y = 40; y <= height - 30; y += 60)
        {
            RenderCanvas.Children.Add(new Line { X1 = 60, Y1 = y, X2 = width, Y2 = y, Stroke = gridBrush, StrokeThickness = 1, Tag = "grid" });
            var tb = new TextBlock { Text = ((int)(height - y)).ToString(), Foreground = Brushes.Gray, FontSize = 9, Tag = "grid" };
            Canvas.SetLeft(tb, 20); Canvas.SetTop(tb, y - 6);
            RenderCanvas.Children.Add(tb);
        }
        var axLbl = new TextBlock { Text = $"{xLabel} / {yLabel}", Foreground = Brushes.SteelBlue, FontSize = 10, FontWeight = FontWeights.SemiBold, Tag = "grid" };
        Canvas.SetLeft(axLbl, 65); Canvas.SetTop(axLbl, 10);
        RenderCanvas.Children.Add(axLbl);
    }

    public void ToggleCoords() { ChkShowCoords.IsChecked = !(ChkShowCoords.IsChecked == true); }
    public void ToggleLabels() { ChkShowLabels.IsChecked = !(ChkShowLabels.IsChecked == true); }

    private void ToggleOption_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && _session is not null) RenderCurrentMode();
    }

    private void AttachEntityEditingHandlers()
    {
        foreach (UIElement child in RenderCanvas.Children)
        {
            if (child is FrameworkElement fe && fe.Tag?.ToString() == "grid") continue;
            child.MouseLeftButtonDown += Entity_MouseDown;
            child.MouseMove += Entity_MouseMove;
            child.MouseLeftButtonUp += Entity_MouseUp;
        }
    }

    private void Entity_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ChkEditEntities.IsChecked != true) return;
        _selectedEntity = (UIElement)sender;
        _isDraggingEntity = true;
        _entityDragStart = e.GetPosition(RenderCanvas);
        _selectedEntity.CaptureMouse();
        e.Handled = true;
    }

    private void Entity_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingEntity || _selectedEntity is null) return;
        var cur = e.GetPosition(RenderCanvas);
        double dx = cur.X - _entityDragStart.X;
        double dy = cur.Y - _entityDragStart.Y;
        _entityDragStart = cur;

        if (!double.IsNaN(Canvas.GetLeft(_selectedEntity)) || !double.IsNaN(Canvas.GetTop(_selectedEntity)))
        {
            double l = double.IsNaN(Canvas.GetLeft(_selectedEntity)) ? 0 : Canvas.GetLeft(_selectedEntity);
            double t = double.IsNaN(Canvas.GetTop(_selectedEntity)) ? 0 : Canvas.GetTop(_selectedEntity);
            Canvas.SetLeft(_selectedEntity, l + dx);
            Canvas.SetTop(_selectedEntity, t + dy);
        }
        else if (_selectedEntity.RenderTransform is TranslateTransform tt)
        {
            tt.X += dx; tt.Y += dy;
        }
        else
        {
            _selectedEntity.RenderTransform = new TranslateTransform(dx, dy);
        }
        e.Handled = true;
    }

    private void Entity_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingEntity) return;
        _isDraggingEntity = false;
        _selectedEntity?.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void BtnEntityGrow_Click(object sender, RoutedEventArgs e) => ResizeSelectedEntity(1.2);
    private void BtnEntityShrink_Click(object sender, RoutedEventArgs e) => ResizeSelectedEntity(0.85);

    private void ResizeSelectedEntity(double factor)
    {
        if (_selectedEntity is FrameworkElement fe && !double.IsNaN(fe.Width) && !double.IsNaN(fe.Height))
        {
            fe.Width = Math.Max(4, fe.Width * factor);
            fe.Height = Math.Max(4, fe.Height * factor);
        }
        else if (_selectedEntity is not null)
        {
            if (_selectedEntity.RenderTransform is ScaleTransform st)
            {
                st.ScaleX *= factor; st.ScaleY *= factor;
            }
            else
            {
                _selectedEntity.RenderTransform = new ScaleTransform(factor, factor);
            }
        }
    }

    private void BtnEntityDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedEntity is not null)
        {
            RenderCanvas.Children.Remove(_selectedEntity);
            _selectedEntity = null;
        }
    }

    private static Point Project3D(double x, double y, double z, double yaw, double pitch, double cx, double cy)
    {
        double x1 = x * Math.Cos(yaw) - z * Math.Sin(yaw);
        double z1 = x * Math.Sin(yaw) + z * Math.Cos(yaw);
        double y2 = y * Math.Cos(pitch) - z1 * Math.Sin(pitch);
        return new Point(cx + x1, cy + y2);
    }

    private void DrawCenteredMessage(string msg)
    {
        var tb = new TextBlock { Text = msg, Foreground = Brushes.LightGray, FontSize = 14, FontFamily = new FontFamily("Consolas") };
        Canvas.SetLeft(tb, 60); Canvas.SetTop(tb, 60);
        RenderCanvas.Children.Add(tb);
    }

    private static double DAttr(XElement el, string name, double def = 0)
        => double.TryParse(el.Attribute(name)?.Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double v) ? v : def;

    private static Brush ParseBrush(string? val, Brush fallback)
    {
        if (string.IsNullOrWhiteSpace(val) || val == "none") return fallback;
        try { return (Brush)new BrushConverter().ConvertFromString(val)!; } catch { return fallback; }
    }

    private void ViewDim_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _session is null) return;
        string ext = System.IO.Path.GetExtension(_currentPath).ToLowerInvariant();
        if (ext is ".fasta" or ".fa" or ".fna" or ".fastq" or ".fq") RenderDna();
        else if (ext is ".pdb" or ".ent" or ".obj") Render3DStructure();
        else if (ext is ".vec" or ".fvecs" or ".ivecs" or ".bvecs") RenderEmbeddings();
    }

    private void Sld3D_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => ViewDim_Changed(sender, e);

    private void ChkAutoRotate_Changed(object sender, RoutedEventArgs e)
    {
        if (ChkAutoRotate.IsChecked == true)
        {
            if (Rb3D.IsChecked != true) Rb3D.IsChecked = true;
            _rotateTimer.Start();
        }
        else
        {
            _rotateTimer.Stop();
        }
    }

    private void BtnAudioPlay_Click(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(_currentPath)) return;
        _audioPlayer ??= new MediaPlayer();
        _audioPlayer.Open(new Uri(_currentPath));
        _audioPlayer.Play();
    }

    private void BtnAudioStop_Click(object sender, RoutedEventArgs e) => _audioPlayer?.Stop();

    public void ZoomIn() => SetZoom(_zoom * 1.2);
    public void ZoomOut() => SetZoom(_zoom / 1.2);
    public void ResetViewTransforms() { SetZoom(1.0); PanTransform.X = 0; PanTransform.Y = 0; ImgPanTransform.X = 0; ImgPanTransform.Y = 0; }

    private void SetZoom(double z)
    {
        _zoom = Math.Clamp(z, 0.2, 8.0);
        ZoomTransform.ScaleX = _zoom; ZoomTransform.ScaleY = _zoom;
        ImgZoomTransform.ScaleX = _zoom; ImgZoomTransform.ScaleY = _zoom;
        TxtZoomPct.Text = $"{_zoom * 100:F0}%";
    }

    private void BtnZoomIn_Click(object sender, RoutedEventArgs e) => ZoomIn();
    private void BtnZoomOut_Click(object sender, RoutedEventArgs e) => ZoomOut();
    private void BtnResetView_Click(object sender, RoutedEventArgs e) => ResetViewTransforms();

    private void Viewport_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        SetZoom(e.Delta > 0 ? _zoom * 1.15 : _zoom / 1.15);
    }

    private void Viewport_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _isPanning = true;
        _panStart = e.GetPosition(this);
        ((UIElement)sender).CaptureMouse();
    }

    private void Viewport_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning) return;
        var cur = e.GetPosition(this);
        double dx = cur.X - _panStart.X;
        double dy = cur.Y - _panStart.Y;
        _panStart = cur;
        PanTransform.X += dx; PanTransform.Y += dy;
        ImgPanTransform.X += dx; ImgPanTransform.Y += dy;
    }

    private void Viewport_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _isPanning = false;
        ((UIElement)sender).ReleaseMouseCapture();
    }
}
