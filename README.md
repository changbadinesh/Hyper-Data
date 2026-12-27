<div align="center">
  <img src="assets/hyperdata_icon.png" alt="Hyper Data Logo" width="120" />
  <h1>Hyper Data</h1>
  <p><strong>High-Speed Windows Viewer, Editor, Inspector, Cleaner &amp; Analyser for AI, ML, Bioinformatics, Medical &amp; Quantum Datasets</strong></p>

  <p>
    <a href="https://github.com/changbadinesh/Hyper-Data/releases/tag/v1.0.0"><img src="https://img.shields.io/badge/release-v1.0.0-blue.svg" alt="Release v1.0.0" /></a>
    <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-green.svg" alt="MIT License" /></a>
    <img src="https://img.shields.io/badge/.NET-8.0%20WPF-512BD4.svg" alt=".NET 8.0 WPF" />
    <img src="https://img.shields.io/badge/Platform-Windows%20x64-0078D6.svg" alt="Windows x64" />
    <img src="https://img.shields.io/badge/Engine-MemoryMapped%20%2B%20DuckDB%20C%2B%2B-orange.svg" alt="MemoryMapped + DuckDB" />
  </p>
</div>

---

## Why Hyper Data?

Modern AI and scientific workflows deal with multi-gigabyte binary, columnar, tensor, genomic, and quantum files that crash text editors or require heavy Python notebooks just to inspect.

**Hyper Data** is a native Windows desktop application built with **zero-copy `MemoryMappedFile` I/O**, **hardware SIMD (`Vector<float>`)**, **out-of-core DuckDB C++**, and a **virtualized WPF UI** so you can open, visualize, clean, edit, and export multi-GB files in milliseconds without hanging your PC.

---

## Download & Quick Start

- **Prebuilt Windows x64 Binary**: Download from [GitHub Releases v1.0.0](https://github.com/changbadinesh/Hyper-Data/releases/tag/v1.0.0) (`HyperData-v1.0.0-win-x64-portable.zip` or `HyperData-v1.0.0-win-x64.exe` + `checksums.sha256`).
- **Build & Run from Source** (requires [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)):
  ```powershell
  git clone https://github.com/changbadinesh/Hyper-Data.git
  cd Hyper-Data
  dotnet run --project "src\DataViewer.App\DataViewer.App.csproj" --configuration Release
  ```

---

## Supported File Formats by Domain

| Domain | Supported Formats | Capabilities |
|---|---|---|
| **LLM, NLP & Model Weights** | `.safetensors`, `.gguf`, `.onnx`, `.pb`, `.pt`/`.pth`, `.pkl`, `.joblib`, `.jsonl`, `.ndjson`, `.vec` | Safe non-executing Pickle VM, zero-copy tensor slicing, GGUF KV inspection, BPE tokenizer, TF-IDF, word embeddings |
| **Columnar Tables & Databases** | `.parquet`, `.csv`, `.tsv`, `.xlsx`, `.arrow`/`.feather`, `.sqlite`/`.db`, `.lance` | Out-of-core DuckDB C++ paging, full SQL console, inline cell editing, Train/Val/Test & K-Fold splits |
| **Arrays & Training Shards** | `.npy`, `.npz`, Sparse `.npz` (CSR/CSC/COO), `.h5`/`.hdf5`, `.tfrecord` | Section-wise N-D paging, CRC32C verification, Sparse `(row, col, val)` edge view |
| **Vector Indexes & Local RAG DBs** | `.fvecs`, `.ivecs`, `.bvecs`, FAISS (`.index`/`.faiss`), HNSWlib (`.bin`), Annoy (`.ann`), Chroma / Qdrant / Milvus Lite | SIMD Top-K Cosine/L2 search, PCA 2D/3D, Parallel Coordinates, Heatmap, Similarity Network |
| **DNA, Proteins & Bioinformatics** | `.pdb`, `.fasta`/`.fa`, `.fastq`/`.fq`, `.vcf`, `.bed`, `.gff`/`.gtf` | AlphaFold-style 3D pLDDT spheres + 2D contact map, 2D/3D DNA double helix, Phred quality & GC% |
| **Medical Imaging** | `.dcm` (DICOM), `.nii` / `.nii.gz` (NIfTI-1) | Native VR/tag inspector, voxel spacing & dimension metadata |
| **Quantum Computing** | `.kmb` (Kickmix Binary), `.kmx` (Kickmix Text), `.qasm` (OpenQASM) | Graphical quantum circuit canvas, gate editing, qubit reconnection, `.kmx`/`.qasm`/`.json`/`.svg` export |
| **Media, Geo, Graphs & Configs** | `.png`, `.jpg`, `.svg`, `.wav`, `.mp4`, `.shp`, `.geojson`, `.kml`, `.gpkg`, `.wkt`, `.obj`, `.dot`, `.gml`, `.graphml`, `.gexf`, `.cyjs`, `.yaml`, `.toml`, `.zip`, `.tar`, `.7z`, Raw Hex | Audacity-style `.wav` waveform + playback, Solid/Wireframe 3D `.obj`, GIS map rendering, interactive entity editing, side-by-side split view |

---

## Core Features

- **Multi-View & Side-by-Side Split Mode**: Switch or compare **Tabular Grid**, **Visual Render** (Zoom/Pan/Auto-Rotate 3D), **Source Code / Text**, **Metadata Tree**, **Hex Editor**, and **Quantum Circuit** views.
- **Dataset Preparation & Cleaning**: Filter (`Contains`, `Equals`, `GreaterThan`, `LessThan`, `Regex`), Sort, Shuffle, Drop Nulls/NaN, Deduplicate, Trim, Add/Delete Rows & Columns, Column Analytics (`Min`, `Max`, `Mean`, `StdDev`), and **PII Redaction**.
- **LLM & ML Pipeline Tools**: **BPE Tokenization** (`.npy` + `.tokenizer.json`), **TF-IDF Matrix**, **Word Embeddings (`.vec`)**, **5-Fold Cross-Validation**, **80/10/10 Train/Val/Test Split**, and **Batch File Merging**.

---

## Documentation & License

- Full documentation: [read.md](read.md)
- Licensed under the **MIT License** — see [LICENSE](LICENSE).
