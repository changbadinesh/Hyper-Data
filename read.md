# HyperData Viewer & Editor — High-Speed AI Dataset Preparation & Multi-Domain Data Inspector

**HyperData Viewer & Editor** is a native Windows PC desktop application (.NET 8 WPF + low-level memory-mapped C# + DuckDB C++ engine) built for mutiple type of datafile visualization **ultra-fast, human-readable inspection, cleaning, pruning, sorting, filtering, editing, analytics, and multi-format export** of small to multi-gigabyte datasets without hanging.

---

## Who Is This For?
- **LLM & NLP Engineers**: Inspect, clean, deduplicate, and split `.jsonl`, `.parquet`, `.csv`, `.arrow`, `.safetensors`, and `.gguf` quantized weights.
- **Image, Audio & Video GenAI Engineers**: Browse `.png`, `.jpg`, `.wav` (PCM samples), `.mp4` (atoms), `.npy`, `.npz`, `.tfrecord`, and `.tar`/`.zip` WebDataset shards.
- **Quantitative Finance & Stock Prediction Teams**: Clean, sort, filter, prune, and compute column statistics on `.csv`, `.tsv`, `.parquet`, `.sqlite`, and `.h5` OHLCV time-series datasets.
- **Medical AI & Neuroimaging Researchers**: Inspect `.dcm` (DICOM tags) and `.nii` / `.nii.gz` (NIfTI-1 volume dimensions, voxel spacing, datatypes).
- **Bioinformatics & DNA AI Researchers**: Page through multi-GB `.fasta`/`.fa`, `.fastq`/`.fq` (with Phred quality & GC%), `.vcf`, `.bed`, and `.gff`/`.gtf` genomic datasets.
- **Quantum Computing Researchers**: Open `.kmb` (Kickmix binary), `.kmx` (Kickmix text), and `.qasm` (OpenQASM) circuits; view them as a **Graphical Quantum Circuit**, edit/reconnect gates & qubits, save back to `.kmb`/`.kmx`, or export to `.kmx`, `.qasm`, `.json`, or `.svg`.
- **MLOps, Security & Knowledge Graph Engineers**: Inspect `.onnx`, `.pb`, `.pt`/`.pth`, `.pkl` (safe non-executing VM), `.joblib`, `.gpickle`, Sparse `.npz` (CSR/COO), FAISS/HNSWlib/Annoy/`.fvecs` vector indexes, Chroma/Qdrant/Lance folders, SBOMs (`.cdx.json`, `.spdx`), lockfiles, and `.sarif` reports.

---

## Key Features

### 1. Low-Level Speed & Section-Wise Loading (No Hanging on Huge Files)
- **Zero-Copy Memory-Mapped I/O (`MappedFileWindow`)**: Uses Windows `MemoryMappedFile` + `SafeMemoryMappedViewHandle` + `ReadOnlySpan<byte>` to map only the visible row/byte window. Opening a multi-GB `.npy`, `.safetensors`, `.fvecs`, `.tfrecord`, `.jsonl`, `.fasta`, or `.kmb` file takes milliseconds and minimal RAM.
- **Out-of-Core DuckDB C++ Engine**: `.parquet`, `.csv`, and `.tsv` files are queried via `DuckDB.NET.Data.Full` (`LIMIT` / `OFFSET` + full SQL console) without loading the whole file into memory.
- **Virtualized WPF Grid & Canvas**: Both the `DataGrid` and the `QuantumCircuitView` canvas use UI virtualization and windowed rendering for 60 FPS scrolling.
- **Hardware SIMD Acceleration**: `Vector<float>` SIMD for `.fvecs` / 2D `.npy` Cosine & L2 Top-K similarity search and statistics.
- **Safe Pickle Inspection**: `.pkl`, `.joblib`, `.gpickle`, and `.pt`/`.pth` are inspected via a non-executing Pickle opcode VM (`PickleSafeVm`) so untrusted files never execute arbitrary Python code.

### 2. Dataset Preparation & Analysis Toolbar
Located directly above the Data Grid in `Data / Prep Grid`:
- **Filter**: Filter rows by any column using `Contains`, `Equals`, `NotEquals`, `GreaterThan`, `LessThan`, or `Regex`.
- **Sort ▲ / Sort ▼**: Numeric-aware ascending/descending sort on any column.
- **Shuffle**: Deterministic Fisher-Yates shuffle (`seed=42`) for unbiased dataset ordering.
- **Drop Nulls/NaN**: Removes rows containing `null`, empty strings, or `NaN`.
- **Deduplicate**: Removes duplicate rows.
- **Trim**: Trims leading/trailing whitespace across all cells.
- **Prune Col**: Drops the selected column from the working view/export.
- **+ Add Row / - Del Row / Inline Edit**: Add new rows, delete selected rows, or double-click any editable cell to modify values.
- **Stats**: Computes per-column `Count`, `Nulls`, `Unique`, `Min`, `Max`, `Mean`, and `StdDev`.
- **Export View...**: Export the cleaned/pruned dataset to `.csv`, `.parquet`, `.jsonl`, or `.tsv`.
- **Split Train/Val/Test...**: Automatically shuffles and exports `_train.parquet`, `_val.parquet`, and `_test.parquet` (80% / 10% / 10%).

### 3. Quantum Circuit Viewer & Editor (`.kmb`, `.kmx`, `.qasm`)
- **Graphical Quantum Circuit Tab**: Renders qubit wires (`q0..qN`), control dots (`•`), targets (`⊕`), single-qubit gates, measurements, and `@enter`/`@exit` scope annotations with zoom and click-to-select.
- **Reconnect & Edit**: Click any gate to change its gate type, reconnect `Q0`/`Q1`/`Q2` qubits, insert new gates, or delete gates.
- **`.kmx` Text View & Editor**: View or edit the circuit in human-readable `.kmx` syntax and apply changes back to the binary circuit.
- **Export**: Save as `.kmb`, `.kmx`, `.qasm` (OpenQASM 2.0), `.json`, or `.svg`.

---

## Supported File Formats

| Domain / Category | Formats |
|---|---|
| **Arrays & Tensors** | `.npy`, `.npz`, Sparse `.npz` (CSR/CSC/COO), `.h5` / `.hdf5`, `.tfrecord` |
| **Columnar & DBs** | `.parquet`, `.csv`, `.tsv`, `.feather` / `.arrow`, `.sqlite` / `.db`, `.lance` folders |
| **Model Weights & Graphs** | `.safetensors`, `.gguf`, `.onnx`, `.pb`, `.pt` / `.pth`, `.pkl`, `.joblib`, `.gpickle` |
| **Vector Indexes & Local DBs** | `.fvecs`, `.ivecs`, `.bvecs`, FAISS (`.index`/`.faiss`), HNSWlib (`.bin`), Annoy (`.ann`), Chroma / Qdrant / Milvus Lite folders |
| **Medical AI** | `.dcm` (DICOM), `.nii` / `.nii.gz` (NIfTI-1) |
| **DNA / Bioinformatics** | `.fasta` / `.fa` / `.fna`, `.fastq` / `.fq`, `.vcf`, `.bed`, `.gff` / `.gff3` / `.gtf` |
| **Quantum Computing** | `.kmb` (Kickmix Binary), `.kmx` (Kickmix Text), `.qasm` (OpenQASM) |
| **Plain Text & Configs** | `.txt`, `requirements.txt`, `.yaml`, `.yml`, `.toml`, `.dot`, `.gml`, `.vec`, `.obj`, `.wkt`, `.spdx`, `.log`, `poetry.lock`, `uv.lock`, `yarn.lock` |
| **Structured / SBOM / Graph XML/JSON** | `.json`, `.jsonl`, `.ndjson`, `.xml`, `.cdx.json`, `.cdx.xml`, `.spdx.json`, `package-lock.json`, `.sarif`, `.graphml`, `.gexf`, `.cyjs`, `.svg`, `.geojson`, `.kml` |
| **Media, Geo & Archives** | `.png`, `.jpg`/`.jpeg` (with Image Preview), `.wav` (PCM table), `.mp4`, `.gpkg`, `.shp`, `.zip`, `.tar`/`.tgz`, `.7z`, Raw Hex fallback |

---

## How to Build & Run

### Prerequisites
- Windows 10 / 11
- [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

### Run the Application
```powershell
dotnet run --project "src\DataViewer.App\DataViewer.App.csproj" --configuration Release
```
Or launch the compiled binary directly:
`src\DataViewer.App\bin\Release\net8.0-windows\DataViewer.App.exe`

### Run Unit Tests
```powershell
dotnet test "tests\DataViewer.Core.Tests\DataViewer.Core.Tests.csproj" --configuration Release
```

### Generate Sample Test Files
```powershell
dotnet run --project "tools\SampleGenerator\SampleGenerator.csproj" --configuration Release -- ".\sample_data"
```

---

## Project Structure
- `src/DataViewer.Core/` — Low-level memory-mapped I/O, format detectors, binary/text/SQL/DuckDB/quantum/medical/bioinformatics handlers, and `DatasetPrepEngine`.
- `src/DataViewer.App/` — Virtualized WPF desktop application (`MainWindow`, `QuantumCircuitView`, Image Preview, Data Prep toolbar, SQL/Vector query bar, Raw Hex toggle).
- `tests/DataViewer.Core.Tests/` — xUnit test suite covering format round-trips, CRC32C, SIMD search, DuckDB Parquet/CSV, KMB/KMX quantum circuits, and Dataset Prep operations.
- `tools/SampleGenerator/` — Generates sample files for all supported formats in `sample_data/`.
- `sample_data/` — Ready-to-open test files organized into 8 domain folders.

---

## License
This project is licensed under the **MIT License** — anyone is free to copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the software. See [LICENSE](LICENSE) for details.
