# WinPic — Requirements & Software Design Document

**Version:** 1.0  
**Target Platform:** Windows 10 (19041+) / Windows 11 (x64 & ARM64)  
**Technology Stack:** C# / .NET 11 (Windows App SDK / WinUI 3, Direct2D/D3D11, SQLite FTS5, FFmpeg, ONNX Runtime)  
**License:** MIT  

---

## 1. Executive Summary & Product Vision

**WinPic** is a high-performance, native Windows desktop application for viewing, organizing, tagging, and non-destructively editing photos and videos. It is designed as the spiritual successor to **Windows Photo Gallery (WPG / Windows Live Photo Gallery 2012)**—preserving its intuitive folder-based organization, open metadata interoperability, and approachable editing/computational photography tools—while modernizing the architecture for today's high-resolution cameras, modern image/video formats, HDR displays, and massive multi-terabyte media libraries.

### Core Design Pillars

1. **Blazing Performance at Scale:** Engineered for **100,000+ photos and videos** so that libraries of several thousand items feel instantaneous (60–120 FPS scrolling, sub-50 ms search, sub-16 ms viewer navigation).
2. **Folder-First, Zero Vendor Lock-In:** Your files stay where you put them on disk. Tags, ratings, captions, people regions, and geotags are written using industry-standard EXIF/IPTC/XMP metadata (compatible with Windows Explorer, Windows Photo Gallery, and Lightroom) or optional `.xmp` sidecars.
3. **Non-Destructive Safety:** Originals are never overwritten silently. All photo adjustments are stored as lightweight edit recipes with real-time GPU preview, unlimited undo/redo, and one-click *Revert to Original*.
4. **First-Class Video Support:** Videos are not second-class citizens. They support hardware-accelerated playback, hover-scrubbing thumbnails, tagging, people association, star ratings, captions, frame snapshots, and fast lossless trimming.
5. **Privacy-First Local Intelligence:** Face detection, face recognition clustering, duplicate detection, and optional semantic search run 100% locally on the user's CPU/GPU (via ONNX Runtime + DirectML) with zero cloud uploads or subscriptions.

---

## 2. Functional Requirements

### 2.1 Windows Photo Gallery (WPG) Feature Parity Matrix

Every core feature from Windows Vista Photo Gallery and Windows Live Photo Gallery 2012 is accounted for below:

| Category | Feature | Requirement Details | Priority |
| :--- | :--- | :--- | :--- |
| **Library & Folders** | Watched Folders | Monitor multiple local drives, external drives, and network shares (UNC/SMB) without moving or copying files. | P0 |
| | Real-Time Sync | Automatically reflect external file additions, renames, moves, and deletions via `FileSystemWatcher` + periodic reconciliation. | P0 |
| | Date Hierarchy | Browse automatically grouped by Year → Month → Day or Import Session. | P0 |
| **Organization & Tagging** | Descriptive Tags (Keywords) | Add/remove hierarchical and flat keyword tags to single or batched photos/videos. Auto-complete existing tags. | P0 |
| | People Tags | Detect faces automatically or draw manual face boxes; assign person names; batch-confirm face recognition suggestions. | P1 |
| | Geotags (Locations) | Read/write GPS coordinates and reverse-geocoded place names (City, State, Country, Sublocation). | P1 |
| | Star Ratings & Flags | 1–5 star ratings (`Unrated` supported) and binary `Flagged` / `Picked` / `Rejected` states for culling and quick batch actions. | P0 |
| | Captions & Titles | Inline editable captions and titles persisted to metadata and indexed for instant search. | P0 |
| | Batch Date/Time Adjust | Shift timestamps forward/backward across selected items (e.g., fixing wrong camera timezone/clock). | P1 |
| **Search & Filtering** | Instant Search Bar | Sub-50 ms incremental search across filename, folder, caption, tags, people, location, and camera model. | P0 |
| | Multi-Faceted Filters | Filter by Date Range, Rating (`>= N` stars), Flagged status, Media Type (Photo, Video, RAW, Panorama), Tags (`AND`/`OR`/`NOT`), and People (`Alice AND Bob`). | P0 |
| | Flexible Sorting & Grouping | Group by Date Taken, Month, Folder, Rating, File Type, or None; sort by Date Taken, Date Modified, Name, Size, Rating, or Dimensions. | P0 |
| **Viewing** | Smooth Zoomable Grid | Continuous thumbnail size slider from dense micro-grid to large tile cards, with optional overlay badges (rating, video duration, RAW, edited). | P0 |
| | Single-Item Viewer | Fast full-resolution viewing with bottom filmstrip, smooth zoom/pan (Fit, 100%, 200%, free zoom), pixel loupe, and EXIF/Info side panel. | P0 |
| | Full-Screen Slideshow | Configurable themes (Plain, Fade, Pan & Zoom / Ken Burns, Classic, Travel), speed, shuffle, loop, mixed photo+video playback, and optional audio soundtrack. | P1 |
| **Photo Editing** | Auto Adjust | One-click automatic exposure, contrast, white balance, and optional horizon straighten. | P1 |
| | Light & Tone | Exposure, Brightness, Contrast, Highlights, Shadows, Whites, Blacks, Tone Curve, and live RGB/Luminance Histogram with clipping warnings. | P1 |
| | Color & Detail | Color Temperature, Tint, Saturation, Vibrance, Sharpen, Clarity, Luminance & Color Noise Reduction. | P1 |
| | Geometry | Freeform & preset aspect-ratio Crop (Original, 4:3, 3:2, 16:9, 1:1, 4x6, 5x7, 8x10) with composition grids; Straighten slider + auto-horizon; Rotate 90° CW/CCW; Flip H/V. | P0 |
| | Retouch & Red-Eye | Click/drag Red-Eye removal; Spot Healing / Blemish Retouch brush (content-aware inpainting/cloning). | P1 |
| | Color Effects & B&W | Classic WPG Black & White filters (Standard, Red, Orange, Yellow, Green, Blue lens simulation), Sepia, Cyanotype, Vignette, and custom Presets/LUTs. | P1 |
| | Revert to Original | Non-destructive edit history; always preserve original bytes and allow single-click revert or exporting edited copies. | P0 |
| **WPG "Create" Suite** | Panorama Stitching | Select 2+ overlapping photos to automatically align, warp (spherical/cylindrical/planar), seam-blend, and crop into a seamless panorama. | P2 |
| | Photo Fuse | Combine best regions from multiple similar group shots (e.g., fix blinking eyes or frowns) using auto-alignment and seamless Poisson/graph-cut blending. | P2 |
| | Auto Collage | Generate blended organic collages or clean customizable grid collages from selected photos. | P2 |
| **Import, Print & Share** | Device & Folder Import | Import from SD cards, cameras, and phones (MTP/WPD & mass storage) with automatic time-gap event grouping, duplicate skipping, rename templates, and bulk initial tagging. | P1 |
| | Print Studio | Full-page, 5×7 (2-up), 4×6 (4-up), Wallet (9-up), and Contact Sheet layouts; Fit vs. Crop-to-fill; print sharpening; DPI warnings; ICC color profile support. | P2 |
| | Batch Resize, Rename & Export | Pattern-based batch rename; batch resize/convert (JPEG, PNG, WebP, HEIC, AVIF, TIFF) with optional EXIF/GPS stripping and watermarks; Windows Share & Email resize helper. | P1 |

---

### 2.2 Video Viewing, Organization & Tagging Requirements

Videos receive parity with photos throughout the library and dedicated playback/lightweight utility tools:

1. **Broad Codec & Container Support:** Native hardware-decoded playback for `.mp4`, `.mov`, `.mkv`, `.avi`, `.wmv`, `.webm`, `.m4v`, `.mts`/`.m2ts`, `.3gp` covering H.264/AVC, H.265/HEVC (10-bit & HDR), AV1, VP9, MPEG-2, and ProRes—without forcing the user to buy paid codec packs.
2. **Grid Experience & Hover Scrubbing:**
   - Instant representative thumbnail (auto-selected past initial black frames) with duration and resolution badges (e.g., `4K 60fps`, `01:24`).
   - **Hover Scrubbing:** Moving the cursor horizontally across a video tile scrubs through a pre-generated filmstrip sprite (e.g., 12–16 keyframes) at 60 FPS with zero file-decoding stall.
3. **Full Organization & Metadata Parity:**
   - Assign **keyword tags**, **people tags** (with optional timestamped appearance markers), **star ratings**, **flags**, **captions**, and **geotags** to any video.
   - Read and display rich video technical metadata: codec, resolution, frame rate, bitrate, audio channels/codec, creation date, GPS location, and duration.
   - Persist metadata into SQLite immediately and synchronize to standard MP4/MOV/MKV metadata atoms (or `.xmp` sidecar per user preference).
4. **Playback Controls:**
   - Hardware-accelerated D3D11 playback with smooth timeline scrubbing, waveform/chapter indicators, frame-by-frame stepping (`,` / `.`), variable speed (`0.25x` to `4.0x`), volume/mute, audio track selection, and subtitle/CC toggle.
   - Seamless video playback inside mixed photo+video slideshows.
5. **Lightweight Video Utilities:**
   - **Capture Frame (Snapshot):** Extract the current video frame at full native resolution as JPEG/PNG, automatically inheriting the video's Date Taken + playback offset, GPS location, tags, and people.
   - **Fast Lossless Trim:** Set In (`I`) and Out (`O`) markers on the timeline and export a trimmed copy using stream copy (`-c copy`, completes in < 1 second with zero quality loss) or optional frame-accurate re-encode.
   - **Rotate / Fix Orientation Metadata:** Losslessly update rotation flags (`90°/180°/270°`) for sideways phone videos.

---

### 2.3 Modern Enhancements & Differentiators (Beyond Classic WPG)

| Feature | Description | Value Add |
| :--- | :--- | :--- |
| **Modern Formats & Camera RAW** | Full support for **HEIC/HEIF**, **AVIF**, **WebP**, **JPEG XL (JXL)**, animated GIF/WebP/APNG, and **RAW** (`CR2`, `CR3`, `NEF`, `ARW`, `DNG`, `ORF`, `RAF`, `RW2`). Uses embedded RAW JPEG preview for instant browsing and full 16-bit LibRaw demosaicing when editing. | Handles modern iPhones, Android phones, and mirrorless cameras natively. |
| **Side-by-Side Comparison (2-Up / 4-Up)** | Synchronized pan & zoom across 2 to 4 photos (e.g., burst shots) with sharpness heat-indicators and 1-key `Pick`/`Reject` culling. | Dramatically speeds up selecting the sharpest photo from bursts. |
| **Duplicate & Similar Photo Finder** | Detects both **exact duplicates** (SHA-256 content hash) and **near-duplicates / bursts** (perceptual pHash/dHash + visual similarity) with safe "Keep Best / Delete Rest to Recycle Bin" workflows. | Reclaims gigabytes of wasted disk space safely. |
| **Smart Albums & Virtual Copies** | Dynamic saved queries (e.g., *"4+ Star Videos from 2026"*, *"Untagged Family Photos"*) and multiple non-destructive edit variants (e.g., Color + B&W) of a single original file without duplicating bytes on disk. | Brings Lightroom-class workflow to a fast consumer-friendly app. |
| **Interactive Map View** | Clustered pins on an interactive map showing where photos/videos were taken; drag-and-drop un-geotagged items onto the map to assign GPS coordinates. | Visual geographic exploration of travel libraries. |
| **Local On-Device AI (Optional)** | Downloadable, 100% offline ONNX models accelerated via DirectML: (1) **Face Detection & Clustering**, (2) **Natural-Language Semantic Search** (e.g., *"golden retriever at sunset"* via CLIP/SigLIP), and (3) **Blur/Aesthetic Quality Scoring**. | Cloud-level smarts with complete privacy and zero recurring cost. |
| **Color Management & HDR** | Full ICC profile awareness (sRGB, Display P3, AdobeRGB) mapped to the monitor's Windows ICC profile, plus Windows HDR/Wide Color Gamut display support. | Accurate colors on modern OLED/wide-gamut monitors. |
| **Copy/Paste Edit Recipes** | Copy adjustments (`Ctrl+Shift+C`) from one photo and paste (`Ctrl+Shift+V`) selectively onto 500 selected photos in milliseconds. | Massive productivity boost for batch editing. |
| **External Editor Round-Trip** | "Open in External Editor" (Photoshop, GIMP, Affinity, Paint.NET, DaVinci Resolve) with automatic file-change detection on save. | Integrates smoothly into pro/prosumer toolchains. |

---

### 2.4 Non-Functional Requirements & Performance Budgets

Performance is a first-class architectural constraint. All benchmarks are measured on a mid-range desktop (6-core CPU, 16 GB RAM, NVMe SSD, integrated or mid-range GPU) against **10,000-item** (typical target) and **100,000-item** (stress target) mixed photo/video libraries:

| Metric | 10,000-Item Target | 100,000-Item Target | Verification Method |
| :--- | :--- | :--- | :--- |
| **Cold App Startup (to interactive grid)** | `< 600 ms` | `< 1,000 ms` | ETW / Stopwatch startup benchmark |
| **Initial Library Scan (metadata + embedded thumbs)** | `< 15 sec` (SSD) | `< 2.5 min` (SSD) | Synthetic corpus ingestion harness |
| **Incremental Startup Sync (no changes)** | `< 250 ms` | `< 1,500 ms` | Directory timestamp + USN/enumerator check |
| **Gallery Grid Scrolling** | `60–120 FPS` (0 dropped frames) | `60–120 FPS` | Frame-time telemetry (`p99 < 16.6 ms`) |
| **Full-Text Search & Facet Filter** | `< 20 ms` | `< 60 ms` | SQLite FTS5 + covering index query timer |
| **Viewer Next/Previous Photo Switch** | `< 16 ms` (pre-decoded) | `< 16 ms` (pre-decoded) | SwapChain present latency |
| **Editor Slider Drag (24 MP RAW/JPEG)** | `60 FPS` (`< 16 ms/frame`) | `60 FPS` | Direct2D GPU render loop benchmark |
| **RAM Footprint (Idle / Active Browsing)** | `< 350 MB` / `< 800 MB` | `< 500 MB` / `< 1.2 GB` | Private working set + bounded LRU caches |
| **Crash & Data-Loss Tolerance** | Zero original corruption | Zero original corruption | Atomic temp-write + SQLite WAL crash tests |

---

## 3. User Experience (UX) & Interface Design

### 3.1 Workspace Layout

WinPic uses a clean, native **Windows 11 Fluent Design** layout inspired by Windows Photo Gallery's approachable three-pane structure, upgraded with collapsible panels and instant mode switching:

```text
+---------------------------------------------------------------------------------------------------+
| [WinPic]  [Gallery] [Viewer] [Edit] [People] [Map]  |  [ Search tags, people, captions... (Ctrl+F) ] |
+---------------------------------------------------------------------------------------------------+
| Command Bar: [+ Import] [Sort v] [Group v] [Filter v] [Slideshow] [Create v] | [Zoom ----o----]  |
+-------------------+-----------------------------------------------------------+-------------------+
| NAVIGATION PANE   | MAIN VIEWPORT (Virtualized GPU-Accelerated Grid)          | INSPECTOR PANE    |
|                   |                                                           | (Collapsible)     |
| > All Media (14k) |  ▼ December 2026 (48 items)                               | [Selected Thumb]  |
| > Favorites (★4+) |  +--------+ +--------+ +--------+ +--------+ +--------+   | IMG_4821.HEIC     |
| > Flagged (32)    |  | [img]  | | [img]  | | [vid]  | | [img]  | | [img]  |   | 4032×3024 · 3.4MB |
| > Videos (612)    |  | ★★★★☆  | | ★★★★★  | | ▶ 0:42 | | RAW    | | ★★★☆☆  |   | ★★★★☆  [Flag]     |
|                   |  +--------+ +--------+ +--------+ +--------+ +--------+   |                   |
| FOLDERS           |  +--------+ +--------+ +--------+ +--------+ +--------+   | Caption:          |
|  ▼ Pictures       |  | [img]  | | [img]  | | [img]  | | [img]  | | [img]  |   | [Add caption...]  |
|    > 2026 Trips   |  +--------+ +--------+ +--------+ +--------+ +--------+   |                   |
|    > Family       |                                                           | Tags:             |
|  > Videos         |  ▼ November 2026 (112 items)                              | [Beach x][Trip x] |
|                   |  +--------+ +--------+ +--------+ +--------+ +--------+   | [+ Add tag...]    |
| TAGS              |  | [img]  | | [img]  | | [vid]  | | [img]  | | [img]  |   |                   |
|  > Travel (420)   |  +--------+ +--------+ +--------+ +--------+ +--------+   | People:           |
|  > Nature (890)   |                                                           | (●) Alice  (●) Bob|
|                   |                                                           |                   |
| PEOPLE            |                                                           | Camera / EXIF:    |
|  (●) Alice (310)  |                                                           | Sony A7 IV · 35mm |
|  (●) Bob (185)    |                                                           | f/1.8 · 1/500 ·100|
|                   |                                                           |                   |
| SMART ALBUMS      |                                                           | Location:         |
|  > 5-Star 2026    |                                                           | [Mini Map Pin]    |
+-------------------+-----------------------------------------------------------+-------------------+
| Status: 14,284 items (4 selected) | Indexing: Up to date | Background AI: Idle   [256px ---o---] |
+---------------------------------------------------------------------------------------------------+
```

### 3.2 Primary View Modes

1. **Gallery View:** Virtualized justified or uniform-aspect grid with sticky group headers (Date/Folder/Rating), smooth Ctrl+Scroll thumbnail resizing, drag-and-drop tagging (drag photos onto a tag or person in the sidebar), and inline quick-actions on hover.
2. **Single Viewer Mode:** Edge-to-edge canvas with dark neutral backdrop (`#121212` / `#1E1E1E` for accurate color perception), auto-hiding bottom filmstrip, quick face-box overlay toggle, video playback bar (for videos), and instantaneous arrow-key navigation.
3. **Side-by-Side Compare Mode:** 2-up or 4-up synchronized viewport for burst culling, with linked zoom/pan and one-click "Keep Winner."
4. **Non-Destructive Edit Mode:** GPU `SwapChainPanel` viewport with Before/After split-wipe (`\`), live RGB histogram at top-right, collapsible tool sections (Auto, Light, Color, Detail, Crop/Straighten, Retouch/Red-Eye, Effects/Presets), History panel, and Revert/Export bar.
5. **People Hub:** Dedicated view of confirmed people avatars + "Unconfirmed Suggestions" queue where users can confirm dozens of clustered faces in seconds.
6. **Map View:** Clustered geographic pins with timeline scrubber and drag-to-geotag panel.

### 3.3 Keyboard-First Power Workflow

| Shortcut | Action |
| :--- | :--- |
| `Enter` / `Esc` | Open selected item in Viewer / Return to Gallery |
| `Left` / `Right` | Previous / Next item (instant pre-decoded switch) |
| `1` – `5` / `0` | Set 1–5 Star Rating / Clear Rating |
| `P` / `X` / `U` | Flag (Pick) / Reject / Unflag |
| `F` / `F11` | Toggle Full-Screen / Start Slideshow (`F5`) |
| `E` | Enter Non-Destructive Editor |
| `C` | Compare selected items Side-by-Side |
| `T` / `K` | Focus Quick Tag input |
| `I` | Toggle Info / EXIF Inspector Pane |
| `\` (Backslash) | Hold/Toggle Before & After Original comparison in Editor |
| `Ctrl+Shift+C` / `V` | Copy / Paste Edit Recipe across selected photos |
| `Space` | Play/Pause video (in Viewer) or Toggle Selection (in Grid) |
| `,` / `.` | Step video backward / forward 1 frame |
| `Ctrl+Z` / `Ctrl+Y` | Unlimited Undo / Redo (edits, tags, ratings, moves) |

---

## 4. System Architecture & Technology Stack

### 4.1 High-Level Component Architecture

WinPic follows a **Clean Modular Architecture** where the WinUI 3 presentation layer is strictly decoupled from storage, indexing, GPU imaging, video playback, metadata I/O, and AI engines.

```mermaid
flowchart TB
    subgraph UI["Presentation Layer (WinPic.App — WinUI 3 / MVVM)"]
        GalleryUI["Virtualized Gallery Grid\n(ItemsRepeater + Custom Layout)"]
        ViewerUI["Viewer & Compare Canvas\n(SwapChainPanel + Video Surface)"]
        EditorUI["Non-Destructive Editor\n(Live GPU Controls + Histogram)"]
        WizardsUI["Import / Print / Create Wizards"]
    end

    subgraph Core["Application & Domain Layer (WinPic.Core)"]
        CatalogSvc["Catalog & Query Service"]
        IndexPipe["Multi-Stage Indexing Pipeline\n(System.Threading.Channels)"]
        EditCoord["Edit Recipe & Command Stack\n(Undo/Redo + Batch Paste)"]
        TaskSched["Background Priority Scheduler\n(Viewport LIFO + Idle AI)"]
    end

    subgraph Engines["Native & Managed Engine Layer"]
        Storage["WinPic.Storage\n(SQLite WAL + FTS5 + Packfile Cache)"]
        Imaging["WinPic.Imaging\n(WIC + LibRaw + Direct2D/D3D11 + OpenCV)"]
        Video["WinPic.Video\n(FFmpeg / D3D11VA + Frame Capture + Trim)"]
        Metadata["WinPic.Metadata\n(MetadataExtractor + Exiv2/ExifTool Queue)"]
        AI["WinPic.AI (Optional)\n(ONNX Runtime + DirectML)"]
    end

    UI --> Core
    Core --> Storage
    Core --> Imaging
    Core --> Video
    Core --> Metadata
    Core --> AI
```

### 4.2 Technology Stack & Rationale

| Layer | Recommended Technology | Rationale & Key Alternatives |
| :--- | :--- | :--- |
| **Runtime & Language** | **.NET 11 (`net11.0` / `net11.0-windows10.0.19041.0`), C# 15** | Latest .NET 11 JIT/PGO, AVX-512/SIMD (`Vector<T>`), `Span<T>`/`Memory<T>` zero-allocation APIs, `System.Threading.Channels`, and ReadyToRun/NativeAOT improvements for fast cold startup. |
| **UI Framework** | **WinUI 3 (Windows App SDK) + CommunityToolkit.Mvvm** | Native Windows 11 Fluent visuals, DirectComposition, `SwapChainPanel` for direct GPU rendering, native WIC/WinRT/Share/WPD integration. *(Alternative: WPF for legacy Windows 7/8 compatibility, though WinUI 3 offers superior composition performance and modern UX.)* |
| **Fast Image Decoding** | **Windows Imaging Component (WIC via Vortice.WIC) + LibRaw** | WIC leverages hardware-accelerated native Windows codecs and reads EXIF thumbnails directly without full decoding. LibRaw provides industry-standard 16-bit camera RAW demosaicing. SkiaSharp/ImageSharp as fallback for JXL/SVG. |
| **GPU Photo Editing** | **Direct2D + Direct3D11 (`Vortice.Windows`) + Custom HLSL Shaders** | Runs the entire non-destructive edit graph on the GPU in 16-bit half-float (`R16G16B16A16_FLOAT`) at 60–120 FPS with zero CPU roundtrips and native ICC color management (`CLSID_D2D1ColorManagement`). |
| **Computational Photo** | **OpenCvSharp4 (OpenCV 4.x)** | Battle-tested algorithms for Panorama Stitching (`Stitcher`), Photo Fuse (homography alignment + `seamlessClone` / graph-cut blending), Auto Collage, and Spot Healing (`inpaint`). |
| **Video Engine** | **FFmpeg (`FFmpeg.AutoGen` / `FlyleafLib` D3D11VA) or `libmpv`** | Universal format/codec support (H.264, HEVC 10-bit, AV1, MKV, ProRes) with D3D11 GPU zero-copy rendering, exact frame-stepping, fast keyframe sprite generation, full-res frame snapshots, and instant lossless `-c copy` trimming. |
| **Metadata Read/Write** | **Read:** `MetadataExtractor` (pure C#)<br>**Write:** **Exiv2** (P/Invoke) or persistent **ExifTool `-stay_open`** worker | Pure C# `MetadataExtractor` parses EXIF/IPTC/XMP/MP4 headers in `< 1 ms` during bulk scans. Exiv2/ExifTool guarantees safe, non-corrupting metadata writes across complex JPEG/RAW/HEIC/MP4 files. |
| **Catalog Database** | **SQLite (`Microsoft.Data.Sqlite`) in WAL Mode + FTS5** | Zero-configuration embedded relational DB; handles 100k–1M rows effortlessly with covering indexes, memory-mapped I/O, and sub-20 ms full-text search. |
| **Thumbnail Cache** | **Sharded Binary Packfiles (`.wpcache`) + Bounded In-Memory LRU** | Eliminates Windows NTFS penalty of opening/enumerating tens of thousands of tiny loose `.jpg` files; provides sequential I/O and O(1) offset reads. |
| **On-Device AI** | **Microsoft.ML.OnnxRuntime.DirectML** | Hardware-accelerated inference on any DirectX 12 GPU (NVIDIA, AMD, Intel) with automatic CPU fallback—no CUDA install required. |

### 4.3 Solution Project Layout

```text
winpic/
├── src/
│   ├── WinPic.App/              # WinUI 3 executable, XAML views, ViewModels, SwapChain hosts
│   ├── WinPic.Core/             # Domain models, indexing pipeline, query engine, undo/redo, services
│   ├── WinPic.Storage/          # SQLite catalog, migrations, FTS5 queries, thumbnail packfile store
│   ├── WinPic.Imaging/          # WIC decoder, LibRaw wrapper, Direct2D/HLSL edit graph, OpenCV tools
│   ├── WinPic.Video/            # FFmpeg/D3D11VA playback surface, sprite generator, snapshot & trim
│   ├── WinPic.Metadata/         # Fast metadata reader, WPG/MWG XMP mapper, atomic write queue
│   └── WinPic.AI/               # Optional ONNX models: SCRFD/ArcFace faces, CLIP search, blur score
├── tests/
│   ├── WinPic.Core.Tests/       # Unit & integration tests for catalog, search, indexing, sync
│   ├── WinPic.Imaging.Tests/    # Golden-image visual regression tests for GPU edit pipeline
│   └── WinPic.Benchmarks/       # BenchmarkDotNet + synthetic 10k/100k library perf harness
└── docs/
    └── REQUIREMENTS_AND_DESIGN.md
```

---

## 5. Data Model, Storage & Metadata Interoperability

### 5.1 SQLite Catalog Schema

The SQLite catalog runs with:
- `PRAGMA journal_mode = WAL;` (concurrent readers never block background index writers)
- `PRAGMA synchronous = NORMAL;` (fast durable commits)
- `PRAGMA mmap_size = 268435456;` (256 MB memory-mapped reads)
- `PRAGMA foreign_keys = ON;`

```mermaid
erDiagram
    Folders ||--o{ MediaItems : contains
    MediaItems ||--o{ MediaTags : has
    Tags ||--o{ MediaTags : applied_to
    MediaItems ||--o{ FaceRegions : detects
    People ||--o{ FaceRegions : identified_as
    MediaItems ||--o{ EditRecipes : has_variants
    MediaItems ||--o{ VideoMarkers : has_chapters
    Albums ||--o{ AlbumItems : groups
    MediaItems ||--o{ AlbumItems : belongs_to

    Folders {
        int FolderId PK
        string Path UK
        int ParentFolderId FK
        bool IsWatchedRoot
        int64 LastScannedUtc
    }

    MediaItems {
        int MediaId PK
        int FolderId FK
        string FileName
        int MediaType "0=Photo,1=Video,2=RAW"
        int64 FileSize
        int64 FileModifiedUtc
        int64 DateTakenUtc
        int Width
        int Height
        int Orientation
        int DurationMs "Nullable, Videos"
        int Rating "0-5"
        int Flag "0=None,1=Pick,-1=Reject"
        string Caption
        double Latitude "Nullable"
        double Longitude "Nullable"
        string LocationName
        string CameraMakeModel
        bytes ContentHash "SHA-256 prefix/full"
        int64 PerceptualHash "64-bit dHash/pHash"
        int64 ThumbCacheKey
        bool HasEdits
        bool MetadataDirty
    }

    Tags {
        int TagId PK
        string Name
        int ParentTagId FK
        string FullPath UK
    }

    People {
        int PersonId PK
        string DisplayName
        int CoverFaceId FK
        bytes CentroidEmbedding "512-float quantized"
    }

    FaceRegions {
        int FaceId PK
        int MediaId FK
        int PersonId FK "Nullable"
        float RectX
        float RectY
        float RectW
        float RectH
        int TimestampMs "Nullable, Video keyframe"
        bool IsConfirmed
        bytes FaceEmbedding
    }

    EditRecipes {
        int RecipeId PK
        int MediaId FK
        string VariantName "Default or Virtual Copy"
        string RecipeJson "Non-destructive pipeline JSON"
        int64 UpdatedUtc
    }

    Albums {
        int AlbumId PK
        string Name
        bool IsSmartAlbum
        string SmartQueryJson
    }
```

#### Key Performance Indexes
- `CREATE INDEX IX_Media_DateTaken ON MediaItems(DateTakenUtc DESC, MediaId);` — Instant timeline scrolling.
- `CREATE INDEX IX_Media_Folder_Date ON MediaItems(FolderId, DateTakenUtc DESC);` — Instant folder filtering.
- `CREATE INDEX IX_Media_Rating_Flag ON MediaItems(Rating, Flag, DateTakenUtc DESC);` — Instant top-rated/flagged views.
- `CREATE INDEX IX_Media_PHash ON MediaItems(PerceptualHash);` — Fast candidate grouping for near-duplicate detection.
- `CREATE VIRTUAL TABLE MediaSearchFts USING fts5(FileName, Caption, TagsText, PeopleText, LocationName, CameraMakeModel, content='');` — Synchronized via triggers/service for `< 20 ms` prefix & phrase search.

### 5.2 Multi-Tier Thumbnail & Preview Packfile Cache

Storing 50,000 loose `.jpg` thumbnails in a directory degrades NTFS performance severely. WinPic uses a **3-tier caching hierarchy**:

| Tier | Resolution & Format | Storage Medium | Budget / Policy | Purpose |
| :--- | :--- | :--- | :--- | :--- |
| **L1 (GPU/RAM)** | `256×256`–`384×384` `ID2D1Bitmap` / `SoftwareBitmap` | Bounded In-Memory W-TinyLFU Cache | Configurable (default `512 MB` RAM / `256 MB` VRAM) | Zero-latency 120 FPS grid scrolling |
| **L2 (Grid Packfile)** | `320 px` max edge, WebP Q80 (~8–15 KB/item) + Video 16-frame hover sprite (~45 KB/video) | Sharded append-only `.wpcache` binary packfiles indexed by `(ShardId, ByteOffset, ByteLength)` in SQLite | ~150 MB per 10,000 photos; background compaction when fragmentation > 25% | Eliminates disk decode latency across restarts |
| **L3 (Preview Packfile)** | `1600 px` max edge, JPEG/WebP Q85 (primarily for slow RAW/HEIC/network files) | Sharded `.wpprev` LRU disk cache | Configurable cap (default `2 GB`–`5 GB`) | Instant Viewer display before full-res decode finishes |

### 5.3 Metadata Standards & Windows Photo Gallery Interoperability

To guarantee full interoperability with **Windows Explorer**, **Windows Photo Gallery**, **Adobe Lightroom**, and **DigiKam**, WinPic maps user metadata to established XMP/IPTC/EXIF schemas:

| WinPic Field | Photo Standard (JPEG/TIFF/HEIC/PNG/DNG) | Video Standard (MP4/MOV/MKV) |
| :--- | :--- | :--- |
| **Keyword Tags** | `XMP-dc:Subject` + `XMP-lr:HierarchicalSubject` + `XMP-microsoft:LastKeywordXMP` + `IPTC:Keywords` | `QuickTime:Keywords` / `XMP-dc:Subject` (or `.xmp` sidecar) |
| **People Regions** | **Both** `MWG-RS:RegionList` (Lightroom/Modern) **and** `XMP-MP:RegionInfo` (Windows Photo Gallery native!) | `XMP-dc:Subject` person name + `.xmp` sidecar / SQLite timestamped regions |
| **Star Rating** | `XMP-xmp:Rating` (1–5) + `XMP-microsoft:RatingPercent` (1, 25, 50, 75, 99 for Windows Explorer) | `XMP-xmp:Rating` + QuickTime/Matroska rating tag |
| **Caption / Title** | `XMP-dc:Description` + `EXIF:ImageDescription` + `IPTC:Caption-Abstract` | `QuickTime:Description` / `Matroska:Summary` |
| **Geotag (GPS & Place)** | `EXIF:GPSLatitude/Longitude` + `IPTC:City/Province-State/Country-PrimaryLocationName` | `QuickTime:GPSCoordinates` (`©xyz` atom) |
| **Date Taken** | `EXIF:DateTimeOriginal` + `EXIF:OffsetTimeOriginal` (timezone-aware) | `QuickTime:CreateDate` / `MediaCreateDate` |

#### Safe Metadata Write Pipeline
- **Configurable Write Policy:**
  1. *Embedded (WPG Default for JPEG/HEIC/MP4)* — Writes directly to media files via an **atomic write-to-temp → verify → replace** operation (`File.Replace`), preserving original file creation timestamps if desired.
  2. *Non-Invasive XMP Sidecar (Default for Camera RAW, Optional for All)* — Writes to `<filename>.xmp` next to the file without ever modifying original camera bytes.
  3. *Catalog-Only Mode* — Keeps edits solely in SQLite with a one-click "Sync Metadata to Files" command.
- **Debounced Background Queue:** Tagging 500 photos updates SQLite in `< 20 ms` (instant UI feedback) and marks `MetadataDirty = 1`. A background writer batches file updates cleanly without ever freezing the UI.

---

## 6. Core Subsystem Designs

### 6.1 High-Performance Indexing, Virtualization & Viewport Prioritization

To keep a 10,000–100,000+ item library responsive even during initial import or fast scrollbar dragging, WinPic separates **lightweight index materialization** from **pixel decoding**:

```mermaid
sequenceDiagram
    participant FS as FileSystem / Watcher
    participant Pipe as Indexing Channel Pipeline
    participant DB as SQLite Catalog + Packfile
    participant Grid as Virtualized Gallery Grid
    participant Decode as Viewport LIFO Decode Pool

    FS->>Pipe: Stage 1: Fast File Enumeration (FileSystemEnumerable)
    Pipe->>DB: Bulk Insert Stub Rows (Batched Transactions of 500)
    DB-->>Grid: Notify Lightweight Index Array (~48 bytes/item)
    Note over Grid: 100k items = ~4.8 MB RAM.<br/>Scrollbar & groups render immediately!

    Grid->>Decode: Request visible tile IDs (Viewport Window + 2 rows buffer)
    Note over Decode: LIFO Priority Queue:<br/>Cancel off-screen requests immediately!
    Decode->>DB: Check L2 Packfile Cache
    alt Cache Hit
        DB-->>Decode: Return WebP bytes (O(1) file offset)
        Decode-->>Grid: Upload to GPU Bitmap (< 2 ms)
    else Cache Miss
        Decode->>FS: WIC Embedded EXIF Thumb / Fast Scale / FFmpeg Keyframe
        Decode->>DB: Async write to L2 Packfile
        Decode-->>Grid: Upload to GPU Bitmap (< 8 ms)
    end

    Pipe->>DB: Stage 2 (Background): Extract Full EXIF/XMP/Video Metadata & FTS5 Index
    Pipe->>DB: Stage 3 (Idle-Only): Perceptual Hash, Video Hover Sprites, Face Detection
```

#### Key Performance Engineering Techniques
1. **Virtual Data Projection:** The UI never loads 50,000 full `MediaItemViewModel` objects. Instead, the Gallery binds to a compact flat array of `struct MediaIndexSlot { int MediaId; long DateTicks; ushort AspectRatioFixed; byte MediaType; byte RatingAndFlag; }` (~20 bytes/item). Full metadata is only fetched for the ~60 visible tiles and the selected item in the Inspector.
2. **Storage-Aware Concurrency:** On startup/scan, WinPic detects whether a watched volume is an **SSD (no seek penalty)** or **HDD / Network Share** (via Windows `DeviceIoControl` `StorageDeviceSeekPenaltyProperty`).
   - *SSD:* Runs `Environment.ProcessorCount - 1` parallel metadata/thumbnail workers.
   - *HDD / SMB:* Throttles disk reads to `1–2` sequential readers while running decode/compression in parallel on CPU cores—preventing mechanical seek thrashing!
3. **Move/Rename Preservation:** When a user moves a folder of 2,000 photos in Windows Explorer outside WinPic, `FileSystemWatcher` + NTFS **File ID (`GetFileInformationByHandle`)** and quick partial content hashing detect the move and update `FolderId`/`FileName` in place—never losing edits, face tags, or album memberships.
4. **Adjacent Pre-Decoding in Viewer Mode:** When viewing item `N`, a dedicated background worker pre-decodes `N+1`, `N+2`, and `N-1` at display resolution into GPU textures. Pressing `Right Arrow` performs a pointer swap in `< 16 ms`.

---

### 6.2 GPU-Accelerated Non-Destructive Photo Editing Engine

WinPic's editor uses a **Direct2D Effect Graph (`ID2D1Effect`)** hosted inside a WinUI 3 `SwapChainPanel`, operating entirely in **16-bit floating-point linear color space** (`DXGI_FORMAT_R16G16B16A16_FLOAT`) to prevent posterization/banding:

```mermaid
flowchart LR
    Src["Source Bitmap\n(WIC / 16-bit LibRaw)"] --> ColorIn["ICC Input\nColor Management\n(to Linear scRGB)"]
    ColorIn --> Geom["Geometry\n(Rotate / Straighten /\nCrop / Flip)"]
    Geom --> Retouch["Retouch Layer\n(Spot Healing &\nRed-Eye Masks)"]
    Retouch --> Tone["Light & Tone Shader\n(Exposure, Highlights,\nShadows, Whites, Blacks,\nContrast, Tone Curve)"]
    Tone --> Color["Color Shader\n(Temp, Tint, Vibrance,\nSaturation, B&W Mix,\n3D LUT / Presets)"]
    Color --> Detail["Detail Pass\n(Denoise, Clarity,\nUnsharp Mask, Vignette)"]
    Detail --> ColorOut["ICC Display Profile\n& Tone Mapping\n(SDR / HDR Output)"]
    ColorOut --> Screen["SwapChainPanel\n(60–120 FPS Viewport)"]
    Detail --> Hist["GPU Compute Shader\n(Live RGB Histogram\n& Clipping Overlay)"]
```

#### Non-Destructive Edit Recipe Model
Every edit is serialized as a compact, versioned JSON recipe stored in `EditRecipes` (and optionally mirrored to `.xmp` sidecars):
```json
{
  "schemaVersion": 1,
  "crop": { "x": 0.05, "y": 0.0, "w": 0.90, "h": 0.90, "angleDeg": -1.4, "rotation90": 0, "flipH": false },
  "light": { "exposure": 0.35, "contrast": 0.12, "highlights": -0.25, "shadows": 0.40, "whites": 0.05, "blacks": -0.08 },
  "color": { "temperature": 0.15, "tint": -0.02, "vibrance": 0.20, "saturation": 0.05, "bwFilter": null },
  "detail": { "sharpenAmount": 0.30, "clarity": 0.15, "lumaDenoise": 0.10, "vignette": -0.10 },
  "retouch": [
    { "type": "redEye", "cx": 0.412, "cy": 0.284, "radius": 0.008 },
    { "type": "spotHeal", "x": 0.651, "y": 0.192, "radius": 0.015, "sourceX": 0.680, "sourceY": 0.190 }
  ]
}
```
- **Interactive Proxy Rendering:** While editing a 45 MP RAW image, the GPU evaluates the graph on a screen-sized proxy (`<= 2560 px`, or zoomed tile ROI at 100% view) for guaranteed 60 FPS slider responsiveness. On **Export / Save**, the exact same Direct2D graph renders at full native resolution (e.g., `8192×5464`) offscreen via `IWICImagingFactory` + hardware encoder.
- **Original Preservation (WPG Safety):** If a user chooses *"Save Over Original"* instead of *"Export Copy"*, WinPic copies the untouched original into a hidden sibling/managed vault (`.winpic_originals/` or central configurable backup directory) so *Revert to Original* always restores the exact original file.

#### Computational Photography Suite ("Create" Tools)
1. **Panorama Stitching:** Powered by OpenCV `Stitcher` (SIFT/ORB feature matching → bundle adjustment → spherical/cylindrical projection → multi-band gain compensation & seam blending → automatic largest-inscribed-rectangle crop).
2. **Photo Fuse:** Accepts 2–6 similar shots; aligns them to a user-chosen base photo via ECC/homography; detects faces/regions; lets the user click a region (e.g., a person's face) and cycle through candidate frames, compositing the chosen donor pixels seamlessly using Poisson blending (`cv::seamlessClone`).
3. **Auto Collage:** Supports both *Grid Collage* (custom borders, aspect ratios, spacing, captions) and *Blended Collage* (face-aware smart cropping so heads are never cut off, feathered alpha/Voronoi transitions).

---

### 6.3 Video Playback, Hover Scrubbing & Utilities Engine

1. **Zero-Copy Hardware Playback:** Uses `FFmpeg` (via `FFmpeg.AutoGen` / `FlyleafLib`) decoding with **D3D11VA / DXVA2** directly into a shared Direct3D11 texture rendered onto WinUI 3's `SwapChainPanel`. This achieves minimal CPU usage (`< 5%` for 4K 60fps HEVC/AV1) and supports exact frame stepping, HDR tonemapping, and all open/proprietary containers.
2. **Hover-Scrubbing Sprite Sheets:** During background enrichment, WinPic extracts 12–16 evenly spaced keyframes using fast keyframe-only seeking (`AVSEEK_FLAG_BACKWARD` + `AVDISCARD_NONKEY`, taking `< 150 ms` per video) and packs them into a single horizontal WebP sprite sheet stored in the L2 packfile cache. Hovering over a video tile simply shifts the UV texture offset on the GPU—instant 60 FPS scrubbing!
3. **Lossless Trimming & Frame Capture:**
   - **Trim:** Invokes FFmpeg stream-copy (`-ss <in> -to <out> -c copy -map 0 -avoid_negative_ts make_zero`) for near-instant, zero-generation-loss trimming, with an optional checkbox for *"Frame-Accurate Re-encode"* when cutting mid-GOP.
   - **Snapshot:** Captures the decoded full-resolution video frame, saves as JPEG/PNG in the same folder, and populates `DateTimeOriginal` (= video creation time + frame timestamp), GPS coordinates, and tags automatically.

---

### 6.4 Privacy-First On-Device AI Subsystem (Optional Plugin/Pack)

AI features are **completely optional, opt-in, and 100% offline**. Models are downloaded on demand into `%LocalAppData%\WinPic\Models\` and executed via **ONNX Runtime + DirectML** only when the system is idle (and paused on battery power by default).

| Capability | Recommended ONNX Model | Approximate Size | Pipeline Behavior |
| :--- | :--- | :--- | :--- |
| **Face Detection** | SCRFD-2.5G / RetinaFace | ~3 MB | Detects bounding boxes + 5 facial landmarks (works on photos & video keyframes). |
| **Face Recognition** | ArcFace (MobileFaceNet / ResNet50) | ~15–40 MB | Generates normalized 512-dim embeddings; clusters unknown faces via incremental cosine-similarity / HDBSCAN; suggests matches above configurable confidence threshold (`>= 0.60`). |
| **Semantic Search (Optional)** | SigLIP / MobileCLIP-S2 (Image + Text Encoders) | ~180 MB | Computes image embeddings during idle time; enables natural-language queries (*"birthday cake with candles"*) blended seamlessly with SQLite FTS5 keyword results. |
| **Sharpness / Blur & Eye-Open Score** | Lightweight Laplacian + Landmark EAR | `< 1 MB` | Assists *Duplicate/Burst Culling* and *Photo Fuse* by highlighting sharpest shots with open eyes. |

#### Smart Import Suggestion Engine (`WinPic.AI`)
During USB device (iPhone/Android/Camera via WPD) or folder import, `ImportSuggestionOrchestrator` runs asynchronously on background threads per import group to propose clickable **Group Name** and **Tag** chips (with provenance badges) by fusing up to six local, privacy-first signals:
1. **iCloud Calendar & `.ics` Sync (`ICloudCalendarService`, `IcsCalendarParser`):** Supports direct iCloud CalDAV sync (Apple ID + App-Specific Password encrypted locally with Windows DPAPI `DataProtectionScope.CurrentUser`) AND subscribed `webcal://`/`https://` URLs or local `.ics` files (including RFC 5545 line unfolding and yearly `RRULE` expansion). Events are cached offline in SQLite (`CalendarEvents`) and matched against each import group's time range (±45 min cushion).
2. **Offline Reverse Geocoding (`OfflineReverseGeocoder`):** Matches group GPS EXIF coordinates to cities and national parks completely offline using a built-in gazetteer plus optional local GeoNames `cities.txt`.
3. **Previous Media Library History (`HistoricalLibrarySignalProvider`):** Zero-model mining of the user's existing SQLite catalog for nearby tagged media (within 2 km), same-date recurring events from prior years (birthdays/anniversaries), major holidays, and tag co-occurrence.
4. **Local ONNX Face Recognition (`OnnxFaceRecognitionService`):** Runs SCRFD-500M + ArcFace MobileFaceNet via ONNX Runtime DirectML (with CPU fallback) on representative thumbnails to suggest `People/<Name>` tags against `People` centroids in SQLite.
5. **Local ONNX CLIP Visual Tagging (`OnnxClipVisionService`):** Runs quantized CLIP ViT-B/32 vision + text encoders via DirectML to match thumbnails zero-shot against the user's own existing tag vocabulary plus curated scenes.
6. **Optional Local Ollama VLM (`OllamaVisionClient`):** Strictly local (`http://localhost:11434`) hook to vision-language models (e.g., `gemma3:4b`, `qwen2.5vl:3b`) that fuses sample thumbnails with calendar, GPS, people, and existing user tags to generate natural human-style group titles and tags.

---

## 7. Reliability, Data Safety & Testing Strategy

### 7.1 Data Safety Guarantees
- **Never Destroy Originals:** Deletions go to the **Windows Recycle Bin** (`IFileOperation` / `SHFileOperation`) by default. Permanent delete requires explicit `Shift+Delete` + confirmation.
- **Atomic File Writes:** All metadata updates and saved exports write to `<target>.winpic.tmp` in the same directory, flush to disk (`FlushFileBuffers`), verify file integrity, and atomically swap via `File.Replace`.
- **Read-Only Media Support:** Gracefully handles read-only folders, optical discs, write-protected SD cards, and read-only network shares (automatically falling back to catalog-only metadata storage).
- **Catalog Resilience:** Periodic automatic SQLite `.backup` snapshots + "Rebuild Catalog from Disk Metadata" recovery tool (since all tags/ratings/people are synced back to file metadata/XMP, a lost DB can be reconstructed!).

### 7.2 Testing & Benchmarking Plan
1. **Unit & Integration Tests (`WinPic.Core.Tests`):**
   - SQLite query correctness (multi-facet AND/OR/NOT filters, FTS5 ranking, hierarchical tags).
   - Metadata round-trip tests (write tags, `MP:RegionInfo`, `MWG-RS`, ratings, GPS → re-read with both WinPic and Windows Shell Properties API to verify Explorer compatibility).
   - `FileSystemWatcher` storm tests (bulk move/rename/delete of 1,000 files).
2. **GPU Visual Regression Tests (`WinPic.Imaging.Tests`):**
   - Apply reference edit recipes (exposure, crop, rotate, B&W, vignette, ICC conversion) to golden test images (JPEG, PNG, HEIC, DNG) and assert pixel-delta (`PSNR` / `SSIM`) against known-good reference outputs.
3. **Automated Scale & Performance Harness (`WinPic.Benchmarks`):**
   - Synthetic corpus generator creating **10,000** and **100,000** realistic mixed photo/video libraries (with varied EXIF, tags, people, folders).
   - Automated CI regression gates enforcing the latency and memory budgets in Section 2.4.

---

## 8. Phased Implementation Roadmap

To deliver usable value early and validate performance at every stage, development is organized into 5 incremental phases:

```mermaid
flowchart LR
    P1["Phase 1: Core Engine\n& Blazing Gallery"] --> P2["Phase 2: WPG Tagging,\nSearch & Metadata Sync"]
    P2 --> P3["Phase 3: GPU Editor\n& Video Utilities"]
    P3 --> P4["Phase 4: People AI,\nCreate Suite & Print"]
    P4 --> P5["Phase 5: Power Tools\n(Duplicates, Map, CLIP)"]
```

- **Phase 1 — Foundation, Indexing & High-Speed Viewing (MVP)**
  - Solution scaffolding (WinUI 3 + Clean Architecture projects), SQLite WAL catalog, L1/L2 packfile thumbnail cache.
  - Multi-stage `Channel<T>` indexer + `FileSystemWatcher` + storage-aware concurrency.
  - Virtualized Gallery Grid (Date/Folder grouping, smooth zoom slider) + Single Photo Viewer (adjacent pre-decoding, zoom/pan, filmstrip) + Hardware-accelerated Video Playback & Hover Scrubbing.
  - Basic Inspector pane (EXIF/video technical info) + 10k/100k performance benchmark suite.
- **Phase 2 — Full Windows Photo Gallery Organization & Interoperability**
  - Hierarchical Keyword Tags, Star Ratings, Flags, Captions, Batch Date/Time Adjust, Geotag display.
  - Instant FTS5 Search + Multi-Faceted Filter bar (`AND`/`OR`/`NOT`, rating, date range, media type).
  - Safe background Metadata Sync Engine (WPG + Windows Explorer + Lightroom XMP/IPTC/EXIF compatibility + optional XMP sidecars).
  - Camera/SD Card Import Wizard, Batch Rename, Slideshow (classic + Pan & Zoom themes).
- **Phase 3 — GPU Non-Destructive Photo Editor & Video Tools**
  - Direct2D/D3D11 16-bit float edit graph + `SwapChainPanel` live viewport + RGB Histogram + Before/After split view.
  - Auto Adjust, Light/Tone, Color, Detail, Crop/Straighten, Red-Eye, Spot Healing Retouch, B&W Filters/Presets, Copy/Paste Recipes, Unlimited Undo/Redo, Original preservation & Revert.
  - Full Camera RAW (`LibRaw`) editing support, Batch Resize/Convert/Export, Video Frame Capture & Lossless Stream-Copy Trimming.
- **Phase 4 — People Tagging, Computational Tools & Printing**
  - On-device ONNX Runtime (DirectML) Face Detection & Recognition clustering + People Hub + WPG `MP:RegionInfo` / `MWG-RS` metadata sync.
  - Computational Photography "Create" Suite (OpenCV): Panorama Stitching, Photo Fuse, Auto Collage.
  - Print Studio (multi-layout templates, contact sheets, ICC color management) & Windows Share integration.
- **Phase 5 — Modern Power Features & Polish**
  - Side-by-Side Burst Comparison (2-up/4-up) + Duplicate & Near-Duplicate Finder (SHA-256 + pHash + sharpness scoring).
  - Smart Albums, Virtual Copies, Interactive Map View with drag-and-drop geotagging.
  - Optional offline Semantic Search (CLIP/SigLIP), HDR display polish, MSIX packaging & auto-updates.

---

## 9. Key Architectural Decisions to Confirm

Before starting Phase 1 implementation, the following product/technical preferences should be finalized:

1. **UI Framework Choice:** Proceed with **WinUI 3 (Windows App SDK)** for native Windows 11 Fluent visuals and modern `SwapChainPanel`/DirectComposition performance, or prefer **WPF** (more mature third-party controls, works on older Windows builds)? *(Recommended: WinUI 3)*
2. **Default Metadata Write Policy:** When a user adds tags, ratings, or people, should WinPic by default:
   - *(Recommended)* Embed directly into standard formats (`JPEG`, `HEIC`, `MP4`) via atomic safe-writes (matching Windows Photo Gallery & Windows Explorer) while using `.xmp` sidecars for Camera RAW?
   - Or always use non-invasive `.xmp` sidecars for every file?
3. **Video Playback Backend:** Bundle **FFmpeg (`FFmpeg.AutoGen` + D3D11VA)** / **`libmpv`** for universal codec playback out-of-the-box (adds ~25–40 MB to installer, plays MKV/HEVC/AV1 without Microsoft Store codecs), or rely primarily on built-in Windows Media Foundation? *(Recommended: FFmpeg/D3D11VA for both playback and lossless trimming/sprites)*
4. **AI Features Packaging:** Keep ONNX AI models (Face Recognition, Semantic Search) as an **optional on-demand download** inside Settings so the base installer stays lightweight (`< 80 MB`)? *(Recommended: Yes)*
5. **Initial Target Scope:** Would you like to proceed immediately to scaffolding **Phase 1** after reviewing/adjusting this document?
