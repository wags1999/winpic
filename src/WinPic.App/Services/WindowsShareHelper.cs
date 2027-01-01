using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace WinPic.App.Services;

/// <summary>
/// Native Windows 11 Share Sheet integration for WinUI 3 desktop windows using IDataTransferManagerInterop.
/// </summary>
public static class WindowsShareHelper
{
    private static readonly Guid DataTransferManagerIid = new("A5CAEE9B-8708-49D1-8D36-67D25A8DA00C");

    [ComImport]
    [Guid("3A3DCD6C-3EAB-43DC-BCDE-45671CE800C8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDataTransferManagerInterop
    {
        IntPtr GetForWindow([In] IntPtr appWindow, [In] ref Guid riid);
        void ShowShareUIForWindow(IntPtr appWindow);
    }

    private static IReadOnlyList<string> _pendingPaths = [];
    private static string _pendingTitle = "Share from WinPic";
    private static bool _registered;

    public static void ShareFiles(Window owner, IReadOnlyList<string> filePaths, string? title = null)
    {
        var existing = filePaths.Where(File.Exists).Take(25).ToList();
        if (existing.Count == 0) return;

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(owner);
        var interop = DataTransferManager.As<IDataTransferManagerInterop>();
        var iid = DataTransferManagerIid;
        var ptr = interop.GetForWindow(hwnd, ref iid);
        var dtm = WinRT.MarshalInterface<DataTransferManager>.FromAbi(ptr);

        _pendingPaths = existing;
        _pendingTitle = string.IsNullOrWhiteSpace(title)
            ? (existing.Count == 1 ? Path.GetFileName(existing[0]) : $"{existing.Count} items from WinPic")
            : title;

        if (!_registered)
        {
            dtm.DataRequested += OnDataRequested;
            _registered = true;
        }

        interop.ShowShareUIForWindow(hwnd);
    }

    private static async void OnDataRequested(DataTransferManager sender, DataRequestedEventArgs args)
    {
        var deferral = args.Request.GetDeferral();
        try
        {
            var data = args.Request.Data;
            data.Properties.Title = _pendingTitle;
            data.Properties.Description = _pendingPaths.Count == 1
                ? "Shared via WinPic"
                : $"{_pendingPaths.Count} photos/videos shared via WinPic";

            var files = new List<IStorageItem>(_pendingPaths.Count);
            foreach (var path in _pendingPaths)
            {
                if (!File.Exists(path)) continue;
                try
                {
                    var sf = await StorageFile.GetFileFromPathAsync(path);
                    files.Add(sf);
                }
                catch { }
            }

            if (files.Count > 0)
            {
                data.SetStorageItems(files, readOnly: true);
            }
            else
            {
                args.Request.FailWithDisplayText("Selected files could not be accessed for sharing.");
            }
        }
        catch (Exception ex)
        {
            args.Request.FailWithDisplayText($"Unable to share files: {ex.Message}");
        }
        finally
        {
            deferral.Complete();
        }
    }
}
