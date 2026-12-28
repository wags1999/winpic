using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using WinPic.Core.Models;
using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;

namespace WinPic.App.Controls;

public sealed partial class ImportMediaTile : UserControl
{
    private ImportFileCandidate? _candidate;
    private int _itemIndexInGroup;
    private bool _suppressCheckEvent;
    private CancellationTokenSource? _loadCts;

    public event Action<ImportFileCandidate>? SelectionToggled;
    public event Action<int>? SplitRequested;

    public ImportMediaTile()
    {
        InitializeComponent();
    }

    public void Bind(
        ImportFileCandidate candidate,
        int itemIndexInGroup,
        Func<ImportFileCandidate, CancellationToken, Task<byte[]?>> thumbnailLoader)
    {
        Reset();

        _candidate = candidate;
        _itemIndexInGroup = itemIndexInGroup;

        _suppressCheckEvent = true;
        SelectCheckBox.IsChecked = candidate.IsSelected;
        _suppressCheckEvent = false;

        PlaceholderIcon.Glyph = candidate.MediaType switch
        {
            MediaType.Video => "\uE714",
            MediaType.RawPhoto => "\uE722",
            _ => "\uE91B"
        };
        PlaceholderIcon.Visibility = Visibility.Visible;
        VideoBadge.Visibility = candidate.MediaType == MediaType.Video ? Visibility.Visible : Visibility.Collapsed;
        DupBadge.Visibility = candidate.IsDuplicate ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(TileBorder, $"{candidate.FileName}\n{candidate.TimestampLocal:g}");

        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;
        _ = LoadThumbAsync(candidate, thumbnailLoader, ct);
    }

    public void SyncCheckState()
    {
        if (_candidate is null) return;
        _suppressCheckEvent = true;
        SelectCheckBox.IsChecked = _candidate.IsSelected;
        _suppressCheckEvent = false;
    }

    public void Reset()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        _candidate = null;
        ThumbImage.Source = null;
        PlaceholderIcon.Visibility = Visibility.Visible;
        SplitHereButton.Visibility = Visibility.Collapsed;
    }

    private async Task LoadThumbAsync(
        ImportFileCandidate candidate,
        Func<ImportFileCandidate, CancellationToken, Task<byte[]?>> loader,
        CancellationToken ct)
    {
        try
        {
            var bytes = await Task.Run(() => loader(candidate, ct), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || bytes is null or { Length: 0 }) return;

            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (!ct.IsCancellationRequested && ReferenceEquals(_candidate, candidate))
                {
                    _ = ApplyImageBytesAsync(bytes, candidate, ct);
                }
            });
        }
        catch { }
    }

    private async Task ApplyImageBytesAsync(byte[] bytes, ImportFileCandidate expected, CancellationToken ct)
    {
        try
        {
            if (ct.IsCancellationRequested || !ReferenceEquals(_candidate, expected)) return;

            using var ras = new InMemoryRandomAccessStream();
            await ras.WriteAsync(bytes.AsBuffer());
            ras.Seek(0);

            if (ct.IsCancellationRequested || !ReferenceEquals(_candidate, expected)) return;

            var bmp = new BitmapImage
            {
                DecodePixelWidth = 160,
                DecodePixelType = DecodePixelType.Logical
            };
            await bmp.SetSourceAsync(ras);

            if (!ct.IsCancellationRequested && ReferenceEquals(_candidate, expected))
            {
                ThumbImage.Source = bmp;
                PlaceholderIcon.Visibility = Visibility.Collapsed;
            }
        }
        catch { }
    }

    private void OnCheckChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressCheckEvent || _candidate is null) return;
        _candidate.IsSelected = SelectCheckBox.IsChecked == true;
        SelectionToggled?.Invoke(_candidate);
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_itemIndexInGroup > 0)
        {
            SplitHereButton.Visibility = Visibility.Visible;
        }
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        SplitHereButton.Visibility = Visibility.Collapsed;
    }

    private void OnSplitHereClicked(object sender, RoutedEventArgs e)
    {
        if (_itemIndexInGroup > 0)
        {
            SplitRequested?.Invoke(_itemIndexInGroup);
        }
    }

    private void OnRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (_candidate is null) return;

        var flyout = new MenuFlyout();
        var toggleItem = new MenuFlyoutItem { Text = _candidate.IsSelected ? "Uncheck this item" : "Check this item" };
        toggleItem.Click += (_, _) =>
        {
            if (_candidate is null) return;
            _candidate.IsSelected = !_candidate.IsSelected;
            SyncCheckState();
            SelectionToggled?.Invoke(_candidate);
        };
        flyout.Items.Add(toggleItem);

        if (_itemIndexInGroup > 0)
        {
            var splitItem = new MenuFlyoutItem { Text = "Split new group starting here" };
            splitItem.Icon = new FontIcon { Glyph = "\uE8C6" };
            splitItem.Click += (_, _) => SplitRequested?.Invoke(_itemIndexInGroup);
            flyout.Items.Add(splitItem);
        }

        flyout.ShowAt(TileBorder, e.GetPosition(TileBorder));
    }
}
