using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using WinPic.AI;
using WinPic.AI.Calendar;
using WinPic.AI.Geo;
using WinPic.AI.Ollama;
using WinPic.AI.Onnx;
using WinPic.AI.Signals;
using WinPic.App.ViewModels;
using WinPic.Core.Abstractions;
using WinPic.Core.Services;
using WinPic.Imaging;
using WinPic.Metadata;
using WinPic.Storage;
using WinPic.Video;

namespace WinPic.App;

public partial class App : Application
{
    public static IServiceProvider Services { get; private set; } = null!;
    private Window? _mainWindow;

    public App()
    {
        InitializeComponent();
        UnhandledException += OnAppUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash("AppDomain", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogCrash("UnobservedTask", e.Exception);
            e.SetObserved();
        };
        Services = ConfigureServices();
    }

    private static void OnAppUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        LogCrash("WinUI.UnhandledException", e.Exception);
    }

    private static void LogCrash(string source, Exception? ex)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinPic");
            Directory.CreateDirectory(dir);
            var logPath = Path.Combine(dir, "crash.log");
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{source}]\n{ex}\n\n");
        }
        catch
        {
            // Best-effort crash logging
        }
    }

    private static IServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();
        var appDataRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WinPic");
        Directory.CreateDirectory(appDataRoot);

        var catalogDbPath = Path.Combine(appDataRoot, "catalog.db");
        var settingsPath = Path.Combine(appDataRoot, "settings.json");
        var cacheDir = Path.Combine(appDataRoot, "cache");
        var modelsDir = Path.Combine(appDataRoot, "Models");

        services.AddSingleton<ISettingsService>(_ => new JsonSettingsService(settingsPath));
        services.AddSingleton<ICatalogRepository>(_ => new SqliteCatalogRepository(catalogDbPath));
        services.AddSingleton<IThumbnailCacheStore>(_ => new PackfileThumbnailStore(cacheDir));
        services.AddSingleton<IVideoProcessor, FfmpegVideoProcessor>();
        services.AddSingleton<IMetadataReader, FastMetadataReader>();
        services.AddSingleton<IMetadataWriter, SafeMetadataWriter>();
        services.AddSingleton<IMetadataSyncService, BackgroundMetadataSyncService>();
        services.AddSingleton<IImageDecoder, WicSkiaImageDecoder>();
        services.AddSingleton<IPhotoEditService, PhotoEditPipelineService>();
        services.AddSingleton<ICreateSuiteService, CreateSuiteService>();
        services.AddSingleton<IPrintStudioService, PrintStudioService>();
        services.AddSingleton<IImageAutoRotator, WicImageAutoRotator>();
        services.AddSingleton<IMediaFileOperationsService, WindowsMediaFileOperationsService>();
        services.AddSingleton<ViewportThumbnailScheduler>();
        services.AddSingleton<ViewerPreloadCache>();
        services.AddSingleton<ILibraryIndexer, LibraryIndexer>();
        services.AddSingleton<IFolderWatcherService, FolderWatcherService>();
        services.AddSingleton<PortableDeviceService>();
        services.AddSingleton<BatchRenameService>();
        services.AddSingleton<MediaImportService>();

        // Local AI & Smart Import Suggestions (ONNX DirectML + iCloud Calendar + Offline Geo + Optional Ollama VLM)
        services.AddSingleton(_ => new OnnxModelManager(modelsDir));
        services.AddSingleton(_ => new OfflineReverseGeocoder(modelsDir));
        services.AddSingleton<HistoricalLibrarySignalProvider>();
        services.AddSingleton<ICloudCalendarService>(sp => new ICloudCalendarService(sp.GetRequiredService<ICatalogRepository>(), appDataRoot));
        services.AddSingleton<OnnxFaceRecognitionService>();
        services.AddSingleton<IPeopleTaggingService, PeopleTaggingService>();
        services.AddSingleton<OnnxClipVisionService>();
        services.AddSingleton<OllamaVisionClient>();
        services.AddSingleton<IImportSuggestionService, ImportSuggestionOrchestrator>();

        services.AddSingleton<MainViewModel>();

        return services.BuildServiceProvider();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _mainWindow = new MainWindow(Services.GetRequiredService<MainViewModel>());
        _mainWindow.Activate();
    }
}
