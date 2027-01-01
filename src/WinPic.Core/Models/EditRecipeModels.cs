using System.Text.Json;

namespace WinPic.Core.Models;

public enum EditPreset : byte
{
    None = 0,
    BwClassic = 1,
    BwHighContrast = 2,
    BwRedFilter = 3,
    BwOrangeFilter = 4,
    BwYellowFilter = 5,
    Sepia = 6,
    Vivid = 7,
    WarmFilm = 8,
    CoolCinema = 9,
    FadeVintage = 10
}

public enum RetouchOpType : byte
{
    RedEye = 0,
    SpotHeal = 1
}

public sealed record RetouchStroke(
    RetouchOpType Type,
    float Cx,
    float Cy,
    float Radius);

/// <summary>
/// Versioned non-destructive photo edit recipe stored in SQLite (EditRecipes) and shareable via Copy/Paste Edits.
/// </summary>
public sealed class PhotoEditRecipe
{
    public int SchemaVersion { get; set; } = 1;

    // Geometry
    public int Rotation90 { get; set; } // 0, 90, 180, 270
    public bool FlipHorizontal { get; set; }
    public bool FlipVertical { get; set; }
    public float StraightenDegrees { get; set; } // -45 .. +45
    public float CropX { get; set; } // normalized 0..1
    public float CropY { get; set; }
    public float CropW { get; set; } = 1f;
    public float CropH { get; set; } = 1f;

    // Light & Tone
    public float Exposure { get; set; }   // -2.0 .. +2.0 EV
    public float Contrast { get; set; }   // -1.0 .. +1.0
    public float Highlights { get; set; } // -1.0 .. +1.0
    public float Shadows { get; set; }    // -1.0 .. +1.0
    public float Whites { get; set; }     // -1.0 .. +1.0
    public float Blacks { get; set; }     // -1.0 .. +1.0

    // Color & Creative Presets
    public float Temperature { get; set; } // -1.0 (cool) .. +1.0 (warm)
    public float Tint { get; set; }        // -1.0 (green) .. +1.0 (magenta)
    public float Vibrance { get; set; }    // -1.0 .. +1.0
    public float Saturation { get; set; }  // -1.0 .. +1.0
    public EditPreset Preset { get; set; } = EditPreset.None;

    // Detail & Vignette
    public float Clarity { get; set; }  // -1.0 .. +1.0
    public float Sharpen { get; set; }  //  0.0 .. +1.0
    public float Denoise { get; set; }  //  0.0 .. +1.0
    public float Vignette { get; set; } // -1.0 (darken edges) .. +1.0 (lighten edges)

    // Interactive Retouch Layer (normalized coordinates in post-geometry space)
    public List<RetouchStroke> RetouchOps { get; set; } = [];

    public bool HasCrop =>
        Math.Abs(CropX) > 0.001f ||
        Math.Abs(CropY) > 0.001f ||
        Math.Abs(CropW - 1f) > 0.001f ||
        Math.Abs(CropH - 1f) > 0.001f;

    public bool IsIdentity =>
        Rotation90 % 360 == 0 &&
        !FlipHorizontal &&
        !FlipVertical &&
        Math.Abs(StraightenDegrees) < 0.01f &&
        !HasCrop &&
        Math.Abs(Exposure) < 0.005f &&
        Math.Abs(Contrast) < 0.005f &&
        Math.Abs(Highlights) < 0.005f &&
        Math.Abs(Shadows) < 0.005f &&
        Math.Abs(Whites) < 0.005f &&
        Math.Abs(Blacks) < 0.005f &&
        Math.Abs(Temperature) < 0.005f &&
        Math.Abs(Tint) < 0.005f &&
        Math.Abs(Vibrance) < 0.005f &&
        Math.Abs(Saturation) < 0.005f &&
        Preset == EditPreset.None &&
        Math.Abs(Clarity) < 0.005f &&
        Math.Abs(Sharpen) < 0.005f &&
        Math.Abs(Denoise) < 0.005f &&
        Math.Abs(Vignette) < 0.005f &&
        RetouchOps.Count == 0;

    public PhotoEditRecipe Clone() => new()
    {
        SchemaVersion = SchemaVersion,
        Rotation90 = Rotation90,
        FlipHorizontal = FlipHorizontal,
        FlipVertical = FlipVertical,
        StraightenDegrees = StraightenDegrees,
        CropX = CropX,
        CropY = CropY,
        CropW = CropW,
        CropH = CropH,
        Exposure = Exposure,
        Contrast = Contrast,
        Highlights = Highlights,
        Shadows = Shadows,
        Whites = Whites,
        Blacks = Blacks,
        Temperature = Temperature,
        Tint = Tint,
        Vibrance = Vibrance,
        Saturation = Saturation,
        Preset = Preset,
        Clarity = Clarity,
        Sharpen = Sharpen,
        Denoise = Denoise,
        Vignette = Vignette,
        RetouchOps = [.. RetouchOps]
    };

    public string ToJson() => JsonSerializer.Serialize(this);

    public static PhotoEditRecipe? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<PhotoEditRecipe>(json);
        }
        catch
        {
            return null;
        }
    }
}

public sealed class HistogramData
{
    public int[] Red { get; } = new int[256];
    public int[] Green { get; } = new int[256];
    public int[] Blue { get; } = new int[256];
    public int[] Luma { get; } = new int[256];
    public int MaxBin { get; set; } = 1;
    public double ShadowClipPercent { get; set; }
    public double HighlightClipPercent { get; set; }
}

public sealed class BatchExportOptions
{
    public required string DestinationFolder { get; init; }
    public MediaConvertFormat Format { get; init; } = MediaConvertFormat.Jpeg;
    public int Quality { get; init; } = 92; // 60..100 for JPEG/WebP
    public int MaxEdgePx { get; init; } = 0; // 0 = original native resolution
    public bool ApplyNonDestructiveEdits { get; init; } = true;
    public bool PreserveMetadata { get; init; } = true;
    public string FileNameSuffix { get; init; } = string.Empty;
}

/// <summary>
/// Unlimited Undo / Redo snapshot stack for non-destructive PhotoEditRecipe editing.
/// </summary>
public sealed class EditHistoryStack
{
    private readonly Stack<PhotoEditRecipe> _undo = new();
    private readonly Stack<PhotoEditRecipe> _redo = new();
    private PhotoEditRecipe _current;

    public EditHistoryStack(PhotoEditRecipe? initial = null)
    {
        _current = (initial ?? new PhotoEditRecipe()).Clone();
    }

    public PhotoEditRecipe Current => _current;
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    public void Commit(PhotoEditRecipe nextState)
    {
        _undo.Push(_current.Clone());
        _redo.Clear();
        _current = nextState.Clone();
    }

    public PhotoEditRecipe? Undo()
    {
        if (_undo.Count == 0) return null;
        _redo.Push(_current.Clone());
        _current = _undo.Pop();
        return _current.Clone();
    }

    public PhotoEditRecipe? Redo()
    {
        if (_redo.Count == 0) return null;
        _undo.Push(_current.Clone());
        _current = _redo.Pop();
        return _current.Clone();
    }

    public void Reset(PhotoEditRecipe state)
    {
        _undo.Clear();
        _redo.Clear();
        _current = state.Clone();
    }
}
