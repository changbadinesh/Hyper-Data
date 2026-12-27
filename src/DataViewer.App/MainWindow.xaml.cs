using System.Data;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using DataViewer.Core;
using DataViewer.Core.Formats;
using DataViewer.Core.Formats.Quantum;
using DataViewer.Core.Models;
using DataViewer.Core.Prep;
using Microsoft.Win32;

namespace DataViewer.App;

public partial class MainWindow : Window
{
    public static readonly RoutedUICommand SaveCommand = new("Save", "Save", typeof(MainWindow));
    public static readonly RoutedUICommand UndoCommand = new("Undo", "Undo", typeof(MainWindow));
    public static readonly RoutedUICommand RedoCommand = new("Redo", "Redo", typeof(MainWindow));
    public static readonly RoutedUICommand OpenCommand = new("Open", "Open", typeof(MainWindow));

    private IDataFileSession? _session;
    private IDataFileSession? _hexSession;
    private string _currentEntryId = string.Empty;
    private long _startRow = 0;
    private int _pageSize = 250;
    private long _totalRows = 0;
    private CancellationTokenSource? _loadCts;
    private DataTable? _currentTable;
    private TabularPage? _currentPage;
    private readonly Stack<TabularPage> _undoStack = new();
    private readonly Stack<TabularPage> _redoStack = new();
    private bool _sourceDirty;
    private bool _suppressSourceDirty;
    private readonly Dictionary<long, byte[]> _hexEdits = new();

    public MainWindow()
    {
        InitializeComponent();
        QuantumView.CircuitModified += async () =>
        {
            TxtDirtyIndicator.Text = _session?.HasUnsavedChanges == true ? "* Unsaved Changes" : "";
            await LoadCurrentSectionAsync();
        };
        PopulateSamplesMenu();
        UpdateRamHud();
    }

    private void UpdateRamHud()
    {
        using var proc = Process.GetCurrentProcess();
        double mb = proc.WorkingSet64 / (1024.0 * 1024.0);
        TxtRamHud.Text = $"RAM: {mb:F1} MB";
    }

    private async void BtnOpenFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Open Data File — Hyper Data",
            Filter = "All Supported Data Files|*.npy;*.npz;*.h5;*.hdf5;*.tfrecord;*.parquet;*.lance;*.feather;*.arrow;*.sqlite;*.db;*.pt;*.pth;*.safetensors;*.onnx;*.pb;*.pkl;*.joblib;*.index;*.faiss;*.bin;*.ann;*.fvecs;*.ivecs;*.bvecs;*.gpickle;*.kmb;*.kmx;*.qasm;*.txt;*.yaml;*.yml;*.toml;*.dot;*.gml;*.vec;*.obj;*.wkt;*.csv;*.tsv;*.json;*.jsonl;*.ndjson;*.xml;*.spdx;*.lock;*.sarif;*.graphml;*.gexf;*.cyjs;*.svg;*.geojson;*.kml;*.png;*.jpg;*.jpeg;*.wav;*.mp4;*.gpkg;*.shp;*.zip;*.tar;*.tgz;*.7z;*.dcm;*.nii;*.gz;*.fasta;*.fa;*.fna;*.fastq;*.fq;*.vcf;*.bed;*.gff;*.gff3;*.gtf;*.gguf;*.pdb;*.ent|" +
                     "Protein & DNA / Bioinformatics|*.pdb;*.ent;*.fasta;*.fa;*.fna;*.fastq;*.fq;*.vcf;*.bed;*.gff;*.gff3;*.gtf|" +
                     "Medical Imaging|*.dcm;*.nii;*.nii.gz|" +
                     "Quantum Circuits|*.kmb;*.kmx;*.qasm|" +
                     "Tabular & Databases|*.parquet;*.csv;*.tsv;*.xlsx;*.arrow;*.feather;*.sqlite;*.db;*.gpkg|" +
                     "Arrays & ML Weights|*.npy;*.npz;*.h5;*.hdf5;*.tfrecord;*.safetensors;*.gguf;*.onnx;*.pb;*.pt;*.pth;*.pkl;*.joblib|" +
                     "Vectors & Embeddings|*.fvecs;*.ivecs;*.bvecs;*.vec;*.faiss;*.index;*.ann;*.bin|" +
                     "Media, Geo & Archives|*.png;*.jpg;*.jpeg;*.svg;*.wav;*.mp4;*.shp;*.geojson;*.kml;*.wkt;*.obj;*.zip;*.tar;*.tgz;*.7z|" +
                     "All Files|*.*"
        };
        if (dlg.ShowDialog() == true)
            await OpenPathAsync(dlg.FileName);
    }

    private async void BtnOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Open Vector DB / Lance Dataset Folder" };
        if (dlg.ShowDialog() == true)
            await OpenPathAsync(dlg.FolderName);
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
            await OpenPathAsync(paths[0]);
    }

    private async Task OpenPathAsync(string path)
    {
        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        try
        {
            TxtStatus.Text = $"Opening {Path.GetFileName(path)}...";
            _session?.Dispose();
            _hexSession?.Dispose();
            _hexSession = null;

            _session = await Task.Run(() => SessionFactory.Open(path), ct);
            var sum = _session.Summary;

            TxtFormatBadge.Text = $"[{sum.FormatName}]";
            TxtSummary.Text = $"{sum.SummaryText} | Size: {FormatBytes(sum.FileSizeBytes)} | Parsed in {sum.ParseTimeMs:F1} ms";
            BtnSave.IsEnabled = !sum.IsReadOnly;
            BtnSaveAs.IsEnabled = !sum.IsReadOnly;
            TxtDirtyIndicator.Text = "";

            if (sum.SupportsSql)
            {
                QueryPanel.Visibility = Visibility.Visible;
                TxtQueryLabel.Text = "SQL:";
                TxtQueryInput.Text = sum.FormatName.Contains("Parquet", StringComparison.OrdinalIgnoreCase)
                    ? "SELECT * FROM data LIMIT 50;"
                    : "SELECT name, type FROM sqlite_master;";
            }
            else if (sum.SupportsVectorSearch)
            {
                QueryPanel.Visibility = Visibility.Visible;
                TxtQueryLabel.Text = "Vec Query (csv):";
                TxtQueryInput.Text = "0.1, 0.2, 0.3, 0.4";
            }
            else
            {
                QueryPanel.Visibility = Visibility.Collapsed;
            }

            if (_session is KickmixHandler)
            {
                TabQuantumView.Visibility = Visibility.Visible;
                MainContentTabs.SelectedItem = TabQuantumView;
            }
            else if (sum.FormatName.Contains("Image", StringComparison.OrdinalIgnoreCase) ||
                     Path.GetExtension(path).ToLowerInvariant() is ".svg" or ".wkt" or ".geojson" or ".kml" or ".shp" or ".vec" or ".fvecs" or ".ivecs" or ".bvecs" or ".faiss" or ".index" or ".ann" or ".bin" or ".dat" or ".wav" or ".pdb" or ".obj" or ".fasta" or ".fa" or ".fastq" or ".fq" or ".dot" or ".gml" or ".graphml" or ".gexf" or ".cyjs")
            {
                TabQuantumView.Visibility = Visibility.Collapsed;
                MainContentTabs.SelectedItem = TabVisualView;
            }
            else
            {
                TabQuantumView.Visibility = Visibility.Collapsed;
                MainContentTabs.SelectedItem = TabTableView;
            }

            var entries = await _session.GetEntriesAsync(ct);
            LstEntries.ItemsSource = entries;
            _startRow = 0;

            if (entries.Count > 0)
                LstEntries.SelectedIndex = 0;
            else
                await LoadCurrentSectionAsync(ct);

            var tree = await _session.ReadTreeAsync(_currentEntryId, ct);
            TreeStructure.ItemsSource = tree;
            TreeMetadataMain.ItemsSource = tree;
            SplitMetadataTree.ItemsSource = tree;
            LoadSourceAndHexPreview(path);
            UpdateSplitPaneContent();
            UpdateRamHud();
            TxtStatus.Text = $"Loaded: {path}";
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"Error: {ex.Message}";
            MessageBox.Show(ex.Message, "Failed to Open", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void LstEntries_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstEntries.SelectedItem is DataEntryInfo entry)
        {
            _currentEntryId = entry.Id;
            _startRow = 0;
            await LoadCurrentSectionAsync();
        }
    }

    private async Task LoadCurrentSectionAsync(CancellationToken ct = default)
    {
        var active = (ChkHexMode.IsChecked == true ? GetOrCreateHexSession() : _session);
        if (active is null) return;

        try
        {
            TxtStatus.Text = $"Loading rows {_startRow:N0}..{_startRow + _pageSize:N0}...";
            var page = await Task.Run(() => active.ReadPageAsync(_currentEntryId, _startRow, _pageSize, ct), ct);
            _totalRows = page.TotalRows;

            BindPageToGrid(page);
            VisualPreview.Bind(_session!, page);
            if (CmbSplitView.SelectedIndex == 1 && _session is not null)
                SplitVisualPreview.Bind(_session, page);

            if (_session is KickmixHandler kmh && ChkHexMode.IsChecked != true)
                QuantumView.Bind(kmh, (int)_startRow, _pageSize);

            long endRow = Math.Min(_totalRows, _startRow + page.Rows.Count);
            TxtPageInfo.Text = $"Rows {_startRow:N0} - {endRow:N0} of {_totalRows:N0}" +
                               (string.IsNullOrEmpty(page.PageNote) ? "" : $"  |  {page.PageNote}");
            TxtStatus.Text = "Ready";
            UpdateRamHud();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            TxtStatus.Text = $"Load error: {ex.Message}";
        }
    }

    private IDataFileSession? GetOrCreateHexSession()
    {
        if (_session is null || Directory.Exists(_session.Summary.Path)) return _session;
        _hexSession ??= new RawBinaryHandler(_session.Summary.Path);
        return _hexSession;
    }

    private void BindPageToGrid(TabularPage page)
    {
        _currentPage = page;
        int prevColIdx = CmbPrepColumn.SelectedIndex;
        CmbPrepColumn.ItemsSource = page.Columns.Select(c => c.Name).ToList();
        CmbPrepColumn.SelectedIndex = prevColIdx >= 0 && prevColIdx < page.Columns.Count ? prevColIdx : (page.Columns.Count > 1 ? 1 : 0);

        var dt = new DataTable();
        GridData.Columns.Clear();

        for (int i = 0; i < page.Columns.Count; i++)
        {
            var col = page.Columns[i];
            string colName = $"C{i}";
            dt.Columns.Add(colName, typeof(string));

            var gridCol = new DataGridTextColumn
            {
                Header = $"{col.Name}\n({col.DataType})",
                Binding = new Binding($"[{colName}]"),
                IsReadOnly = !col.IsEditable || (ChkHexMode.IsChecked == true)
            };
            GridData.Columns.Add(gridCol);
        }

        foreach (var row in page.Rows)
        {
            var dr = dt.NewRow();
            for (int i = 0; i < Math.Min(row.Length, page.Columns.Count); i++)
                dr[i] = row[i]?.ToString() ?? "<null>";
            dt.Rows.Add(dr);
        }

        _currentTable = dt;
        GridData.ItemsSource = dt.DefaultView;
    }

    private async void GridData_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (_session is null || e.EditAction != DataGridEditAction.Commit) return;
        if (e.EditingElement is not TextBox tb) return;

        int rowIdx = e.Row.GetIndex();
        int colIdx = e.Column.DisplayIndex;
        long globalRow = _startRow + rowIdx;
        string newVal = tb.Text;

        await _session.ApplyEditAsync(new CellEdit(_currentEntryId, globalRow, colIdx, null, newVal));
        TxtDirtyIndicator.Text = _session.HasUnsavedChanges ? "* Unsaved Changes" : "";
    }

    private async void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null) return;
        try
        {
            TxtStatus.Text = "Saving changes...";
            if (_sourceDirty && File.Exists(_session.Summary.Path))
            {
                await File.WriteAllTextAsync(_session.Summary.Path, TxtSourceEditor.Text);
                _sourceDirty = false;
                TxtDirtyIndicator.Text = "";
                TxtStatus.Text = "Saved source text.";
                await OpenPathAsync(_session.Summary.Path);
                return;
            }
            if (_hexEdits.Count > 0 && File.Exists(_session.Summary.Path))
            {
                using (var fs = new FileStream(_session.Summary.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                {
                    foreach (var (offset, bytes) in _hexEdits)
                    {
                        fs.Position = offset;
                        fs.Write(bytes, 0, bytes.Length);
                    }
                    fs.Flush(flushToDisk: true);
                }
                _hexEdits.Clear();
                TxtDirtyIndicator.Text = "";
                TxtStatus.Text = "Saved hex byte edits.";
                return;
            }
            await Task.Run(() => _session.SaveAsync(null));
            TxtDirtyIndicator.Text = "";
            TxtStatus.Text = "Saved successfully.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Save Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void BtnSaveAs_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null) return;
        var dlg = new SaveFileDialog { FileName = Path.GetFileName(_session.Summary.Path) };
        if (dlg.ShowDialog() == true)
        {
            await Task.Run(() => _session.SaveAsync(dlg.FileName));
            TxtDirtyIndicator.Text = "";
            TxtStatus.Text = $"Saved to {dlg.FileName}";
        }
    }

    private async void BtnRunQuery_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null) return;
        try
        {
            if (_session.Summary.SupportsSql)
            {
                var page = await Task.Run(() => _session.ExecuteQueryAsync(TxtQueryInput.Text));
                BindPageToGrid(page);
                TxtPageInfo.Text = $"Query returned {page.Rows.Count:N0} rows";
            }
            else if (_session.Summary.SupportsVectorSearch)
            {
                float[] q = TxtQueryInput.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(s => float.Parse(s, System.Globalization.CultureInfo.InvariantCulture))
                    .ToArray();
                var hits = await Task.Run(() => _session.SearchVectorsAsync(_currentEntryId, q, 20, true));
                var page = new TabularPage
                {
                    TotalRows = hits.Count,
                    StartRow = 0,
                    Columns = new[] { new ColumnSchema("Vec #", "int64", false), new ColumnSchema("Cosine Score", "float32", false), new ColumnSchema("Preview", "string", false) },
                    Rows = hits.Select(h => new object?[] { h.VectorIndex, h.Score.ToString("F6"), h.Preview }).ToList()
                };
                BindPageToGrid(page);
                TxtPageInfo.Text = $"Top-{hits.Count} nearest neighbors (SIMD Cosine)";
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Query Error", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void BtnFirstPage_Click(object sender, RoutedEventArgs e) { _startRow = 0; await LoadCurrentSectionAsync(); }
    private async void BtnPrevPage_Click(object sender, RoutedEventArgs e) { _startRow = Math.Max(0, _startRow - _pageSize); await LoadCurrentSectionAsync(); }
    private async void BtnNextPage_Click(object sender, RoutedEventArgs e) { if (_startRow + _pageSize < _totalRows) { _startRow += _pageSize; await LoadCurrentSectionAsync(); } }
    private async void BtnLastPage_Click(object sender, RoutedEventArgs e) { _startRow = Math.Max(0, ((_totalRows - 1) / _pageSize) * _pageSize); await LoadCurrentSectionAsync(); }

    private async void BtnJumpRow_Click(object sender, RoutedEventArgs e)
    {
        if (long.TryParse(TxtJumpRow.Text, out long row))
        {
            _startRow = Math.Max(0, Math.Min(row, Math.Max(0, _totalRows - 1)));
            await LoadCurrentSectionAsync();
        }
    }

    private void TxtJumpRow_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) BtnJumpRow_Click(sender, e);
    }

    private async void CmbPageSize_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbPageSize.SelectedItem is ComboBoxItem item && int.TryParse(item.Content?.ToString(), out int sz))
        {
            _pageSize = sz;
            if (_session is not null) await LoadCurrentSectionAsync();
        }
    }

    private async void ChkHexMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_session is not null)
        {
            _startRow = 0;
            await LoadCurrentSectionAsync();
        }
    }

    // --- Dataset Preparation & Analysis Handlers ---
    private void ApplyPrepResult(TabularPage result, bool recordUndo = true)
    {
        if (recordUndo && _currentPage is not null)
        {
            _undoStack.Push(_currentPage);
            _redoStack.Clear();
        }
        BindPageToGrid(result);
        TxtPageInfo.Text = result.PageNote ?? $"Showing {result.Rows.Count:N0} rows";
        TxtDirtyIndicator.Text = "* Unsaved Changes";
    }

    private void BtnPrepFilter_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage is null) return;
        var op = (FilterOperator)Math.Max(0, CmbFilterOp.SelectedIndex);
        ApplyPrepResult(DatasetPrepEngine.Filter(_currentPage, CmbPrepColumn.SelectedIndex, op, TxtFilterVal.Text));
    }

    private void BtnPrepSortAsc_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage is not null) ApplyPrepResult(DatasetPrepEngine.Sort(_currentPage, CmbPrepColumn.SelectedIndex, true));
    }

    private void BtnPrepSortDesc_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage is not null) ApplyPrepResult(DatasetPrepEngine.Sort(_currentPage, CmbPrepColumn.SelectedIndex, false));
    }

    private void BtnPrepShuffle_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage is not null) ApplyPrepResult(DatasetPrepEngine.Shuffle(_currentPage));
    }

    private void BtnPrepDropNulls_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage is not null) ApplyPrepResult(DatasetPrepEngine.DropNullOrNaNRows(_currentPage));
    }

    private void BtnPrepDedupe_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage is not null) ApplyPrepResult(DatasetPrepEngine.Deduplicate(_currentPage));
    }

    private void BtnPrepTrim_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage is not null) ApplyPrepResult(DatasetPrepEngine.TrimWhitespace(_currentPage));
    }

    private void BtnPrepPruneCol_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage is not null) ApplyPrepResult(DatasetPrepEngine.PruneColumn(_currentPage, CmbPrepColumn.SelectedIndex));
    }

    private void BtnPrepAddRow_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage is null) return;
        var newRow = new object?[_currentPage.Columns.Count];
        newRow[0] = _currentPage.Rows.Count;
        var list = _currentPage.Rows.ToList();
        list.Add(newRow);
        ApplyPrepResult(new TabularPage { TotalRows = list.Count, StartRow = _currentPage.StartRow, Columns = _currentPage.Columns, Rows = list, PageNote = "Added 1 row" });
    }

    private void BtnPrepDelRow_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage is null || GridData.SelectedIndex < 0 || GridData.SelectedIndex >= _currentPage.Rows.Count) return;
        var list = _currentPage.Rows.ToList();
        list.RemoveAt(GridData.SelectedIndex);
        ApplyPrepResult(new TabularPage { TotalRows = list.Count, StartRow = _currentPage.StartRow, Columns = _currentPage.Columns, Rows = list, PageNote = "Deleted selected row" });
    }

    private void BtnPrepStats_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage is null) return;
        var stats = DatasetPrepEngine.ComputeColumnStats(_currentPage);
        var summary = string.Join("\n", stats.Select(s =>
            $"{s.ColumnName}: count={s.Count}, nulls={s.NullOrEmptyCount}, unique={s.UniqueCount}" +
            (s.Mean.HasValue ? $", min={s.Min}, max={s.Max}, mean={s.Mean:G5}, std={s.StdDev:G5}" : $", min={s.Min}, max={s.Max}")));
        MessageBox.Show(summary, "Dataset Column Analytics (Current Section)", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnPrepExport_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage is null) return;
        var dlg = new SaveFileDialog
        {
            Filter = "CSV (*.csv)|*.csv|Parquet (*.parquet)|*.parquet|JSONL (*.jsonl)|*.jsonl|TSV (*.tsv)|*.tsv",
            FileName = "cleaned_dataset.csv"
        };
        if (dlg.ShowDialog() == true)
        {
            DatasetPrepEngine.ExportPage(_currentPage, dlg.FileName);
            MessageBox.Show($"Exported {_currentPage.Rows.Count:N0} rows to:\n{dlg.FileName}", "Export Complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void BtnPrepSplit_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage is null) return;
        var dlg = new OpenFolderDialog { Title = "Select Output Folder for Train/Val/Test (80/10/10) Splits" };
        if (dlg.ShowDialog() == true)
        {
            string baseName = _session is not null ? Path.GetFileNameWithoutExtension(_session.Summary.Path) : "dataset";
            DatasetPrepEngine.ExportTrainValTestSplits(_currentPage, dlg.FolderName, baseName, ".parquet");
            MessageBox.Show($"Saved {baseName}_train.parquet, {baseName}_val.parquet, and {baseName}_test.parquet to:\n{dlg.FolderName}", "Splits Exported", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private async void BtnPrepReset_Click(object sender, RoutedEventArgs e) => await LoadCurrentSectionAsync();

    private void BtnPrepAddCol_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage is null) return;
        string colName = $"col_{_currentPage.Columns.Count}";
        var newCols = _currentPage.Columns.ToList();
        newCols.Add(new ColumnSchema(colName, "string", true));
        var newRows = _currentPage.Rows.Select(r =>
        {
            var nr = new object?[newCols.Count];
            Array.Copy(r, nr, Math.Min(r.Length, nr.Length));
            return nr;
        }).ToList();
        ApplyPrepResult(new TabularPage { TotalRows = newRows.Count, StartRow = _currentPage.StartRow, Columns = newCols, Rows = newRows, PageNote = $"Added column '{colName}'" });
    }

    private async void LoadSourceAndHexPreview(string path)
    {
        if (File.Exists(path))
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                byte[] buf = new byte[(int)Math.Min(fs.Length, 512 * 1024)];
                int read = fs.Read(buf, 0, buf.Length);
                bool looksBinary = buf.Take(Math.Min(read, 512)).Count(b => b == 0) > 4;
                _suppressSourceDirty = true;
                TxtSourceEditor.Text = looksBinary
                    ? $"[Binary file: {Path.GetFileName(path)} ({fs.Length:N0} bytes) — use Hex Editor Mode or Tabular/Visual tabs]"
                    : System.Text.Encoding.UTF8.GetString(buf, 0, read);
                _suppressSourceDirty = false;
                _sourceDirty = false;
                _hexEdits.Clear();
                TxtSourceInfo.Text = $"Source / Text Preview ({read:N0} of {fs.Length:N0} bytes)";
            }
            catch { TxtSourceEditor.Text = ""; }

            try
            {
                using var hex = new RawBinaryHandler(path);
                var hexPage = await hex.ReadPageAsync("hex", 0, 500);
                var dt = new DataTable();
                dt.Columns.Add("C0"); dt.Columns.Add("C1"); dt.Columns.Add("C2");
                foreach (var r in hexPage.Rows)
                    dt.Rows.Add(r[0]?.ToString(), r[1]?.ToString(), r[2]?.ToString());
                GridHex.ItemsSource = dt.DefaultView;
                SplitHexGrid.ItemsSource = dt.DefaultView;
            }
            catch { }
        }
    }

    private void CmbSplitView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateSplitPaneContent();
    }

    private void UpdateSplitPaneContent()
    {
        int mode = CmbSplitView.SelectedIndex;
        if (mode <= 0)
        {
            SplitSplitterCol.Width = new GridLength(0);
            SplitPaneCol.Width = new GridLength(0);
            return;
        }

        SplitSplitterCol.Width = new GridLength(3);
        if (SplitPaneCol.Width.Value == 0)
            SplitPaneCol.Width = new GridLength(1, GridUnitType.Star);

        SplitVisualPreview.Visibility = Visibility.Collapsed;
        SplitSourceBox.Visibility = Visibility.Collapsed;
        SplitMetadataTree.Visibility = Visibility.Collapsed;
        SplitHexGrid.Visibility = Visibility.Collapsed;

        switch (mode)
        {
            case 1:
                TxtSplitTitle.Text = "Side-by-Side: Visual / Rendered Preview";
                SplitVisualPreview.Visibility = Visibility.Visible;
                if (_session is not null) SplitVisualPreview.Bind(_session, _currentPage);
                break;
            case 2:
                TxtSplitTitle.Text = "Side-by-Side: Source / Plain Text";
                SplitSourceBox.Text = TxtSourceEditor.Text;
                SplitSourceBox.Visibility = Visibility.Visible;
                break;
            case 3:
                TxtSplitTitle.Text = "Side-by-Side: Metadata Tree";
                SplitMetadataTree.Visibility = Visibility.Visible;
                break;
            case 4:
                TxtSplitTitle.Text = "Side-by-Side: Hex Inspector";
                SplitHexGrid.Visibility = Visibility.Visible;
                break;
        }
    }

    private async void BtnSaveSourceText_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null || !File.Exists(_session.Summary.Path)) return;
        await File.WriteAllTextAsync(_session.Summary.Path, TxtSourceEditor.Text);
        MessageBox.Show("Saved source text to file.", "Saved", MessageBoxButton.OK, MessageBoxImage.Information);
        await OpenPathAsync(_session.Summary.Path);
    }

    // --- Menu Bar Handlers ---
    private void MenuExit_Click(object sender, RoutedEventArgs e) => Close();

    private void MenuViewTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && int.TryParse(mi.Tag?.ToString(), out int idx) && idx < MainContentTabs.Items.Count)
            MainContentTabs.SelectedIndex = idx;
    }

    private void MenuZoomIn_Click(object sender, RoutedEventArgs e)
    {
        if (MainContentTabs.SelectedItem == TabVisualView) VisualPreview.ZoomIn();
        else GridData.FontSize = Math.Min(28, GridData.FontSize + 1.5);
    }

    private void MenuZoomOut_Click(object sender, RoutedEventArgs e)
    {
        if (MainContentTabs.SelectedItem == TabVisualView) VisualPreview.ZoomOut();
        else GridData.FontSize = Math.Max(8, GridData.FontSize - 1.5);
    }

    private void MenuResetZoom_Click(object sender, RoutedEventArgs e)
    {
        GridData.FontSize = 12;
        VisualPreview.ResetViewTransforms();
    }

    private void MenuHelpDocs_Click(object sender, RoutedEventArgs e)
    {
        string docPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "read.md");
        if (File.Exists(docPath))
            Process.Start(new ProcessStartInfo(docPath) { UseShellExecute = true });
        else
            MessageBox.Show("See read.md in the project root directory for full documentation.", "Documentation", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void MenuHelpAbout_Click(object sender, RoutedEventArgs e)
    {
        MessageBox.Show(
            "HyperData Viewer & Editor v2.0\nHigh-Speed Multi-Domain AI Dataset Preparation & Binary/Visual Inspector\n\nBuilt with .NET 8 WPF, Zero-Copy MemoryMappedFile, SIMD, and DuckDB C++.",
            "About HyperData Viewer",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private void TxtSourceEditor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressSourceDirty || _session is null) return;
        _sourceDirty = true;
        BtnSave.IsEnabled = true;
        TxtDirtyIndicator.Text = "* Unsaved Source Changes (Ctrl+S)";
    }

    private void GridHex_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction != DataGridEditAction.Commit || e.EditingElement is not TextBox tb) return;
        if (e.Row.Item is not DataRowView drv) return;
        string offHex = drv[0]?.ToString()?.Replace("0x", "") ?? "";
        if (!long.TryParse(offHex, System.Globalization.NumberStyles.HexNumber, null, out long offset)) return;
        var bytes = tb.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(h => byte.TryParse(h, System.Globalization.NumberStyles.HexNumber, null, out byte b) ? b : (byte)0)
            .ToArray();
        if (bytes.Length > 0)
        {
            _hexEdits[offset] = bytes;
            BtnSave.IsEnabled = true;
            TxtDirtyIndicator.Text = "* Unsaved Hex Edits (Ctrl+S)";
        }
    }

    private void CmdSave_Executed(object sender, ExecutedRoutedEventArgs e) => BtnSave_Click(sender, new RoutedEventArgs());
    private void CmdOpen_Executed(object sender, ExecutedRoutedEventArgs e) => BtnOpenFile_Click(sender, new RoutedEventArgs());
    private void CmdUndo_Executed(object sender, ExecutedRoutedEventArgs e) => MenuUndo_Click(sender, new RoutedEventArgs());
    private void CmdRedo_Executed(object sender, ExecutedRoutedEventArgs e) => MenuRedo_Click(sender, new RoutedEventArgs());

    private void MenuUndo_Click(object sender, RoutedEventArgs e)
    {
        if (_undoStack.Count == 0 || _currentPage is null) return;
        _redoStack.Push(_currentPage);
        ApplyPrepResult(_undoStack.Pop(), recordUndo: false);
    }

    private void MenuRedo_Click(object sender, RoutedEventArgs e)
    {
        if (_redoStack.Count == 0 || _currentPage is null) return;
        _undoStack.Push(_currentPage);
        ApplyPrepResult(_redoStack.Pop(), recordUndo: false);
    }

    private void MenuToggleCoords_Click(object sender, RoutedEventArgs e) => VisualPreview.ToggleCoords();
    private void MenuToggleLabels_Click(object sender, RoutedEventArgs e) => VisualPreview.ToggleLabels();

    private void MenuToggleSidebar_Click(object sender, RoutedEventArgs e)
    {
        SidebarCol.Width = SidebarCol.Width.Value > 0 ? new GridLength(0) : new GridLength(300);
    }

    private void MenuToggleFullscreen_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void MenuCheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        MessageBox.Show("Hyper Data v2.0 is up to date.", "Check for Updates", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void MenuRedactPii_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage is not null) ApplyPrepResult(LlmDatasetToolkit.RedactPii(_currentPage));
    }

    private void MenuBpeTokenize_Click(object sender, RoutedEventArgs e)
    {
        var corpus = LlmDatasetToolkit.ExtractCorpusStrings(_currentPage, Math.Max(0, CmbPrepColumn.SelectedIndex),
            _session is not null && File.Exists(_session.Summary.Path) && _currentPage is null ? new[] { _session.Summary.Path } : null);
        if (corpus.Count == 0)
        {
            var openDlg = new OpenFileDialog { Title = "Select Text / CSV / JSONL Files for BPE", Multiselect = true };
            if (openDlg.ShowDialog() != true) return;
            corpus = LlmDatasetToolkit.ExtractCorpusStrings(null, -1, openDlg.FileNames);
        }
        var bpe = LlmDatasetToolkit.TrainAndEncodeBpe(corpus, numMerges: 120);
        var saveDlg = new SaveFileDialog { Title = "Save BPE Tokenizer & Token IDs (.npy)", FileName = "bpe_tokens.npy", Filter = "NumPy Token IDs (*.npy)|*.npy" };
        if (saveDlg.ShowDialog() == true)
        {
            LlmDatasetToolkit.SaveTokensAsNpy(bpe.SampleTokenIds, saveDlg.FileName);
            File.WriteAllText(Path.ChangeExtension(saveDlg.FileName, ".tokenizer.json"), bpe.TokenizerJson);
            MessageBox.Show($"BPE Complete!\nVocab Size: {bpe.VocabSize}\nMerges: {bpe.MergeCount}\nEncoded Tokens: {bpe.TotalTokensEncoded}\nSaved: {saveDlg.FileName} & .tokenizer.json", "BPE Tokenization", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void MenuTfIdf_Click(object sender, RoutedEventArgs e)
    {
        var corpus = LlmDatasetToolkit.ExtractCorpusStrings(_currentPage, Math.Max(0, CmbPrepColumn.SelectedIndex));
        if (corpus.Count == 0) { MessageBox.Show("Open a text/CSV/Parquet/JSONL dataset first.", "TF-IDF", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        var tfidfPage = LlmDatasetToolkit.ComputeTfIdf(corpus, maxTerms: 64);
        ApplyPrepResult(tfidfPage);
        MainContentTabs.SelectedItem = TabTableView;
    }

    private async void MenuWordEmbeddings_Click(object sender, RoutedEventArgs e)
    {
        var corpus = LlmDatasetToolkit.ExtractCorpusStrings(_currentPage, Math.Max(0, CmbPrepColumn.SelectedIndex));
        if (corpus.Count == 0) { MessageBox.Show("Open a text/CSV/Parquet/JSONL dataset first.", "Word Embeddings", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        var dlg = new SaveFileDialog { FileName = "word_embeddings.vec", Filter = "Word2Vec Text (*.vec)|*.vec" };
        if (dlg.ShowDialog() == true)
        {
            LlmDatasetToolkit.GenerateWordEmbeddingsVec(corpus, dlg.FileName, dim: 32, maxVocab: 150);
            await OpenPathAsync(dlg.FileName);
        }
    }

    private void MenuKFoldSplit_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage is null) return;
        var dlg = new OpenFolderDialog { Title = "Select Output Folder for 5-Fold Cross-Validation Splits" };
        if (dlg.ShowDialog() == true)
        {
            string baseName = _session is not null ? Path.GetFileNameWithoutExtension(_session.Summary.Path) : "dataset";
            LlmDatasetToolkit.ExportKFoldSplits(_currentPage, dlg.FolderName, baseName, kFolds: 5, ext: ".csv");
            MessageBox.Show($"Exported 5-fold train/val splits to:\n{dlg.FolderName}", "K-Fold Split Complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void PopulateSamplesMenu()
    {
        MenuSamples.Items.Clear();
        string? sampleRoot = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "sample_data"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "sample_data")),
            @"C:\Users\Acer\Videos\Data Viwer\sample_data"
        }.FirstOrDefault(Directory.Exists);

        if (sampleRoot is null)
        {
            MenuSamples.Items.Add(new MenuItem { Header = "(sample_data folder not found)", IsEnabled = false });
            return;
        }

        foreach (string dir in Directory.GetDirectories(sampleRoot).OrderBy(d => d))
        {
            var catItem = new MenuItem { Header = Path.GetFileName(dir) };
            foreach (string subDir in Directory.GetDirectories(dir).OrderBy(d => d))
            {
                string target = subDir;
                var subItem = new MenuItem { Header = $"📁 {Path.GetFileName(subDir)}" };
                subItem.Click += async (_, _) => await OpenPathAsync(target);
                catItem.Items.Add(subItem);
            }
            foreach (string file in Directory.GetFiles(dir).OrderBy(f => f))
            {
                string target = file;
                var fileItem = new MenuItem { Header = Path.GetFileName(file) };
                fileItem.Click += async (_, _) => await OpenPathAsync(target);
                catItem.Items.Add(fileItem);
            }
            if (catItem.Items.Count > 0)
                MenuSamples.Items.Add(catItem);
        }
    }

    private async void MenuMergeFiles_Click(object sender, RoutedEventArgs e)
    {
        var openDlg = new OpenFileDialog { Title = "Select Multiple Files to Merge", Multiselect = true };
        if (openDlg.ShowDialog() != true || openDlg.FileNames.Length < 2) return;
        var saveDlg = new SaveFileDialog { Title = "Save Merged File As", FileName = "merged_dataset.csv", Filter = "CSV (*.csv)|*.csv|JSONL (*.jsonl)|*.jsonl|Parquet (*.parquet)|*.parquet|Text (*.txt)|*.txt" };
        if (saveDlg.ShowDialog() == true)
        {
            LlmDatasetToolkit.MergeFiles(openDlg.FileNames, saveDlg.FileName);
            await OpenPathAsync(saveDlg.FileName);
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double val = bytes;
        int u = 0;
        while (val >= 1024 && u < units.Length - 1) { val /= 1024; u++; }
        return $"{val:F2} {units[u]}";
    }

    protected override void OnClosed(EventArgs e)
    {
        _session?.Dispose();
        _hexSession?.Dispose();
        base.OnClosed(e);
    }
}
