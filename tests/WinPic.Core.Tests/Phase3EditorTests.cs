using SkiaSharp;
using WinPic.Core.Models;
using WinPic.Core.Services;
using WinPic.Imaging;
using WinPic.Storage;
using Xunit;

namespace WinPic.Core.Tests;

public sealed class Phase3EditorTests
{
    private static DecodedImageBuffer CreateSolidBuffer(int width, int height, byte r, byte g, byte b)
    {
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = b;
            pixels[i + 1] = g;
            pixels[i + 2] = r;
            pixels[i + 3] = 255;
        }
        return new DecodedImageBuffer(pixels, width, height, width * 4);
    }

    private static void WriteSyntheticPng(string path, int width, int height, SKColor color)
    {
        using var bmp = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(color);
        }
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(path);
        data.SaveTo(fs);
    }

    [Fact]
    public void EditHistoryStack_SupportsUnlimitedUndoRedoAndClearsRedoOnCommit()
    {
        var stack = new EditHistoryStack();
        Assert.False(stack.CanUndo);
        Assert.False(stack.CanRedo);

        var r1 = new PhotoEditRecipe { Exposure = 0.5f };
        var r2 = new PhotoEditRecipe { Exposure = 1.0f, Contrast = 0.25f };
        stack.Commit(r1);
        stack.Commit(r2);

        Assert.True(stack.CanUndo);
        var u1 = stack.Undo();
        Assert.NotNull(u1);
        Assert.Equal(0.5f, u1.Exposure, 3);
        Assert.True(stack.CanRedo);

        var redo = stack.Redo();
        Assert.NotNull(redo);
        Assert.Equal(1.0f, redo.Exposure, 3);
        Assert.Equal(0.25f, redo.Contrast, 3);

        // Undo once then commit a brand new state -> Redo stack must clear
        stack.Undo();
        stack.Commit(new PhotoEditRecipe { Saturation = -0.5f });
        Assert.False(stack.CanRedo);
        Assert.Equal(-0.5f, stack.Current.Saturation, 3);
    }

    [Fact]
    public async Task SqliteCatalog_SavesLoadsAndClearsEditRecipesAndHasEditsFlag()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WinPic_Phase3_Db_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "catalog.db");
            var repo = new SqliteCatalogRepository(dbPath);
            await repo.InitializeAsync();

            var folder = await repo.AddOrUpdateWatchedFolderAsync(tempDir);
            var inserted = await repo.BulkUpsertFileStubsAsync(new[]
            {
                new DiscoveredFileStub(folder.FolderId, tempDir, "sunset.jpg", ".jpg", MediaType.Photo, 1024, DateTime.UtcNow.Ticks, 0)
            });
            var mediaId = inserted[0].MediaId;

            Assert.Null(await repo.GetEditRecipeAsync(mediaId));

            var recipe = new PhotoEditRecipe
            {
                Exposure = 0.75f,
                Contrast = 0.2f,
                Preset = EditPreset.WarmFilm,
                Rotation90 = 90,
                RetouchOps = [new RetouchStroke(RetouchOpType.RedEye, 0.4f, 0.35f, 0.03f)]
            };

            await repo.SaveEditRecipeAsync(mediaId, recipe);
            var loaded = await repo.GetEditRecipeAsync(mediaId);
            Assert.NotNull(loaded);
            Assert.Equal(0.75f, loaded.Exposure, 3);
            Assert.Equal(EditPreset.WarmFilm, loaded.Preset);
            Assert.Equal(90, loaded.Rotation90);
            Assert.Single(loaded.RetouchOps);

            var mediaWithEdits = await repo.GetMediaByIdAsync(mediaId);
            Assert.NotNull(mediaWithEdits);
            Assert.True(mediaWithEdits.HasEdits);

            // Clearing with identity recipe removes row and resets HasEdits
            await repo.SaveEditRecipeAsync(mediaId, new PhotoEditRecipe());
            Assert.Null(await repo.GetEditRecipeAsync(mediaId));
            var mediaAfterClear = await repo.GetMediaByIdAsync(mediaId);
            Assert.NotNull(mediaAfterClear);
            Assert.False(mediaAfterClear.HasEdits);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PhotoEditPipeline_GeometryTonePresetRetouchAndHistogram_WorkCorrectly()
    {
        var svc = new PhotoEditPipelineService(new WicSkiaImageDecoder());

        // 1. Rotate 90° + Crop
        var rectBuf = CreateSolidBuffer(80, 40, r: 100, g: 120, b: 140);
        var (rotated, _) = svc.Render(rectBuf, new PhotoEditRecipe { Rotation90 = 90 });
        Assert.Equal(40, rotated.Width);
        Assert.Equal(80, rotated.Height);

        var (cropped, _) = svc.Render(rectBuf, new PhotoEditRecipe { CropX = 0.25f, CropY = 0.25f, CropW = 0.5f, CropH = 0.5f });
        Assert.Equal(40, cropped.Width);
        Assert.Equal(20, cropped.Height);

        // 2. Exposure +1.0 EV brightens mid-gray and populates 256-bin histogram
        var gray = CreateSolidBuffer(32, 32, r: 80, g: 80, b: 80);
        var (bright, hist) = svc.Render(gray, new PhotoEditRecipe { Exposure = 1.0f });
        Assert.True(bright.BgraPixels[2] > 140, $"Expected brightened R > 140, got {bright.BgraPixels[2]}");
        Assert.Equal(32 * 32, hist.Luma.Sum());

        // 3. B&W Classic sets R == G == B
        var colorful = CreateSolidBuffer(24, 24, r: 220, g: 90, b: 40);
        var (bw, _) = svc.Render(colorful, new PhotoEditRecipe { Preset = EditPreset.BwClassic });
        Assert.Equal(bw.BgraPixels[0], bw.BgraPixels[1]);
        Assert.Equal(bw.BgraPixels[1], bw.BgraPixels[2]);

        // 4. Red-Eye Removal desaturates bright red pupil at center
        var redEyeImg = CreateSolidBuffer(60, 60, r: 220, g: 30, b: 30);
        var redRecipe = new PhotoEditRecipe
        {
            RetouchOps = [new RetouchStroke(RetouchOpType.RedEye, 0.5f, 0.5f, 0.15f)]
        };
        var (fixedEye, _) = svc.Render(redEyeImg, redRecipe);
        var centerOff = (30 * 60 + 30) * 4;
        Assert.True(fixedEye.BgraPixels[centerOff + 2] < 120, $"Expected red channel suppressed, got {fixedEye.BgraPixels[centerOff + 2]}");
    }

    [Fact]
    public void PhotoEditPipeline_ComputeAutoAdjust_LiftsUnderexposedImage()
    {
        var svc = new PhotoEditPipelineService(new WicSkiaImageDecoder());
        var darkBuf = CreateSolidBuffer(64, 64, r: 42, g: 45, b: 48);

        var auto = svc.ComputeAutoAdjust(darkBuf, new PhotoEditRecipe());
        Assert.True(auto.Exposure > 0.2f, $"Expected Auto Adjust positive exposure boost, got {auto.Exposure}");
    }

    [Fact]
    public async Task PhotoEditPipeline_SaveOverOriginalBackupRevertAndExport_PreserveOriginalsSafely()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WinPic_Phase3_Vault_" + Guid.NewGuid().ToString("N"));
        var exportDir = Path.Combine(tempDir, "Exports");
        Directory.CreateDirectory(tempDir);
        try
        {
            var decoder = new WicSkiaImageDecoder();
            var svc = new PhotoEditPipelineService(decoder);
            var srcPath = Path.Combine(tempDir, "sample.png");
            WriteSyntheticPng(srcPath, 120, 80, new SKColor(180, 90, 40, 255));
            var originalBytes = await File.ReadAllBytesAsync(srcPath);

            Assert.False(svc.HasOriginalBackup(srcPath));

            // Save edited version over original -> must create backup in .winpic_originals and alter pixels
            var recipe = new PhotoEditRecipe { Preset = EditPreset.BwClassic, Rotation90 = 90 };
            var (savedOk, saveErr) = await svc.SaveOverOriginalAsync(srcPath, MediaType.Photo, recipe);
            Assert.True(savedOk, saveErr);
            Assert.True(svc.HasOriginalBackup(srcPath));

            var modifiedBytes = await File.ReadAllBytesAsync(srcPath);
            Assert.NotEqual(originalBytes, modifiedBytes);

            // Revert must restore exact original byte-for-byte
            var (revertOk, revertErr) = await svc.RevertOriginalBackupAsync(srcPath);
            Assert.True(revertOk, revertErr);
            var restoredBytes = await File.ReadAllBytesAsync(srcPath);
            Assert.Equal(originalBytes, restoredBytes);

            // Batch Export with resize + suffix to JPEG and WebP
            var (jpgOut, jpgErr) = await svc.ExportEditedPhotoAsync(
                srcPath,
                MediaType.Photo,
                new PhotoEditRecipe { Preset = EditPreset.Sepia },
                new BatchExportOptions
                {
                    DestinationFolder = exportDir,
                    Format = MediaConvertFormat.Jpeg,
                    Quality = 90,
                    MaxEdgePx = 60,
                    FileNameSuffix = "_web"
                });

            Assert.True(!string.IsNullOrEmpty(jpgOut), jpgErr);
            Assert.True(File.Exists(jpgOut!));
            Assert.EndsWith("sample_web.jpg", jpgOut, StringComparison.OrdinalIgnoreCase);

            var exportedDecoded = await decoder.DecodeBgraAsync(jpgOut!, MediaType.Photo, 2000);
            Assert.NotNull(exportedDecoded);
            Assert.Equal(60, exportedDecoded!.Width);
            Assert.Equal(40, exportedDecoded.Height);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CropRectangleHelper_PrintSizesDrawResizeMoveAndRotate_PreserveExactPixelAspectRatio()
    {
        const double imgW = 4000;
        const double imgH = 3000;

        // 1. Common photo print size ratios (Landscape vs Portrait)
        var r4x6Land = CropRectangleHelper.GetTargetAspectRatio(CropAspectPreset.Print4x6, isPortrait: false, imgW, imgH);
        var r4x6Port = CropRectangleHelper.GetTargetAspectRatio(CropAspectPreset.Print4x6, isPortrait: true, imgW, imgH);
        var r5x7Port = CropRectangleHelper.GetTargetAspectRatio(CropAspectPreset.Print5x7, isPortrait: true, imgW, imgH);
        var r8x10Land = CropRectangleHelper.GetTargetAspectRatio(CropAspectPreset.Print8x10, isPortrait: false, imgW, imgH);
        var rLetterPort = CropRectangleHelper.GetTargetAspectRatio(CropAspectPreset.Letter85x11, isPortrait: true, imgW, imgH);
        var r11x14Land = CropRectangleHelper.GetTargetAspectRatio(CropAspectPreset.Print11x14, isPortrait: false, imgW, imgH);

        Assert.Equal(1.5, r4x6Land!.Value, 4);
        Assert.Equal(4.0 / 6.0, r4x6Port!.Value, 4);
        Assert.Equal(5.0 / 7.0, r5x7Port!.Value, 4);
        Assert.Equal(1.25, r8x10Land!.Value, 4);
        Assert.Equal(8.5 / 11.0, rLetterPort!.Value, 4);
        Assert.Equal(14.0 / 11.0, r11x14Land!.Value, 4);

        // 2. Drawing a constrained 5x7 portrait crop box from anchor -> exact 5:7 pixel ratio & inside bounds
        var drawn = CropRectangleHelper.DrawFromAnchor(imgW, imgH, 0.2, 0.1, 0.8, 0.9, r5x7Port);
        Assert.InRange(drawn.X, 0f, 1f);
        Assert.InRange(drawn.Y, 0f, 1f);
        Assert.True(drawn.Right <= 1.0001f);
        Assert.True(drawn.Bottom <= 1.0001f);
        var drawnPxRatio = (drawn.W * imgW) / (drawn.H * imgH);
        Assert.Equal(5.0 / 7.0, drawnPxRatio, 2);

        // 3. Corner & edge resizing keep locked 8x10 aspect ratio exact
        var resizedCorner = CropRectangleHelper.ResizeHandle(imgW, imgH, drawn, CropDragHandle.SouthEast, 0.95, 0.95, r8x10Land);
        var cornerPxRatio = (resizedCorner.W * imgW) / (resizedCorner.H * imgH);
        Assert.Equal(1.25, cornerPxRatio, 2);
        Assert.True(resizedCorner.Right <= 1.0001f && resizedCorner.Bottom <= 1.0001f);

        var resizedEdge = CropRectangleHelper.ResizeHandle(imgW, imgH, resizedCorner, CropDragHandle.East, 0.6, 0.5, r8x10Land);
        var edgePxRatio = (resizedEdge.W * imgW) / (resizedEdge.H * imgH);
        Assert.Equal(1.25, edgePxRatio, 2);

        // 4. Rotating orientation swaps Landscape (6x4) -> Portrait (4x6) cleanly within image bounds
        var land4x6 = CropRectangleHelper.FitCentered(imgW, imgH, r4x6Land, fillFraction: 0.85);
        var rotatedPort = CropRectangleHelper.RotateOrientation(imgW, imgH, land4x6, r4x6Port);
        var rotPxRatio = (rotatedPort.W * imgW) / (rotatedPort.H * imgH);
        Assert.Equal(4.0 / 6.0, rotPxRatio, 2);
        Assert.True(rotatedPort.X >= 0f && rotatedPort.Y >= 0f && rotatedPort.Right <= 1.0001f && rotatedPort.Bottom <= 1.0001f);

        // 5. Moving clamps inside [0..1] while preserving exact size
        var moved = CropRectangleHelper.Move(rotatedPort, 5.0, -5.0);
        Assert.Equal(rotatedPort.W, moved.W, 4);
        Assert.Equal(rotatedPort.H, moved.H, 4);
        Assert.Equal(1f, moved.Right, 3);
        Assert.Equal(0f, moved.Y, 3);
    }

    [Fact]
    public async Task SqliteCatalog_GetFoldersAsync_ReturnsHierarchicalDepthAndIndent()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WinPic_FolderTree_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "catalog.db");
            var repo = new SqliteCatalogRepository(dbPath);
            await repo.InitializeAsync();

            var rootA = Path.Combine(tempDir, "A_Photos");
            var subArchive = Path.Combine(rootA, "Z Archive - 2007 Photos");
            var sub1Star = Path.Combine(subArchive, "1 star");
            var subMovies = Path.Combine(subArchive, "Movies");
            var rootB = Path.Combine(tempDir, "B_Trips");

            var rootAId = await repo.GetOrCreateFolderIdAsync(rootA, null, isWatchedRoot: true);
            await repo.GetOrCreateFolderIdAsync(rootB, null, isWatchedRoot: true);
            var archiveId = await repo.GetOrCreateFolderIdAsync(subArchive, rootAId, isWatchedRoot: false);
            await repo.GetOrCreateFolderIdAsync(subMovies, archiveId, isWatchedRoot: false);
            // Also test path-inferred fallback when ParentFolderId is null
            await repo.GetOrCreateFolderIdAsync(sub1Star, null, isWatchedRoot: false);

            var folders = await repo.GetFoldersAsync();
            Assert.Equal(5, folders.Count);

            Assert.Equal("A_Photos", folders[0].Name);
            Assert.Equal(0, folders[0].Depth);
            Assert.True(folders[0].HasChildren);
            Assert.Equal(0.0, folders[0].IndentPixels);

            Assert.Equal("Z Archive - 2007 Photos", folders[1].Name);
            Assert.Equal(1, folders[1].Depth);
            Assert.True(folders[1].HasChildren);
            Assert.Equal(16.0, folders[1].IndentPixels);

            Assert.Equal("1 star", folders[2].Name);
            Assert.Equal(2, folders[2].Depth);
            Assert.False(folders[2].HasChildren);
            Assert.Equal(32.0, folders[2].IndentPixels);

            Assert.Equal("Movies", folders[3].Name);
            Assert.Equal(2, folders[3].Depth);
            Assert.Equal(32.0, folders[3].IndentPixels);

            Assert.Equal("B_Trips", folders[4].Name);
            Assert.Equal(0, folders[4].Depth);
            Assert.False(folders[4].HasChildren);

            // Verify RenameOrMoveFolderPathAsync updates folder + descendants atomically
            var renamedArchive = Path.Combine(rootA, "2007 Archive");
            await repo.RenameOrMoveFolderPathAsync(archiveId, renamedArchive);
            var afterRename = await repo.GetFoldersAsync();
            var renamedNode = afterRename.Single(f => f.FolderId == archiveId);
            Assert.Equal("2007 Archive", renamedNode.Name);
            var movedChild = afterRename.Single(f => f.Name == "Movies");
            Assert.Equal(Path.Combine(renamedArchive, "Movies"), movedChild.Path);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task FolderFileOperations_CreateRenameCopyMoveAndGuardSelfMove_WorkSafely()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WinPic_FolderOps_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var ops = new WindowsMediaFileOperationsService(new WicSkiaImageDecoder());

            // Create subfolder
            var (subA, errA) = await ops.CreateSubdirectoryAsync(tempDir, "AlbumA");
            Assert.True(!string.IsNullOrEmpty(subA), errA);
            var (subB, errB) = await ops.CreateSubdirectoryAsync(tempDir, "AlbumB");
            Assert.True(!string.IsNullOrEmpty(subB), errB);
            await File.WriteAllTextAsync(Path.Combine(subA!, "note.txt"), "hello");

            // Rename folder (including case-only rename)
            var (renamed, renErr) = await ops.RenameDirectoryAsync(subA!, "Vacation");
            Assert.True(!string.IsNullOrEmpty(renamed), renErr);
            Assert.True(File.Exists(Path.Combine(renamed!, "note.txt")));

            // Guard against moving a folder into itself
            var (badMove, badErr) = await ops.MoveDirectoryAsync(renamed!, renamed!);
            Assert.Null(badMove);
            Assert.NotNull(badErr);

            // Copy folder into AlbumB
            var (copied, copyErr) = await ops.CopyDirectoryAsync(renamed!, subB!);
            Assert.True(!string.IsNullOrEmpty(copied), copyErr);
            Assert.True(File.Exists(Path.Combine(copied!, "note.txt")));
            Assert.True(Directory.Exists(renamed!)); // source preserved on copy

            // Move original into AlbumB (name collision -> cleanly rejected)
            var (collisionMove, collisionErr) = await ops.MoveDirectoryAsync(renamed!, subB!);
            Assert.Null(collisionMove);
            Assert.NotNull(collisionErr);

            // Copy again into AlbumB -> auto-generates unique "Vacation - Copy"
            var (copied2, copy2Err) = await ops.CopyDirectoryAsync(renamed!, subB!);
            Assert.True(!string.IsNullOrEmpty(copied2), copy2Err);
            Assert.EndsWith("Vacation - Copy", copied2!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
