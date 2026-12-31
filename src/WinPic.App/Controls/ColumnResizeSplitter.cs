using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace WinPic.App.Controls;

/// <summary>
/// Lightweight WinUI 3 column resize splitter with native West-East resize cursor,
/// subtle hover highlight, pointer-captured smooth drag, and double-tap reset.
/// </summary>
public sealed class ColumnResizeSplitter : Grid
{
    private readonly Border _indicator;
    private bool _isDragging;
    private double _dragStartX;
    private double _dragStartWidth;

    public double MinTargetWidth { get; set; } = 150;
    public double MaxTargetWidth { get; set; } = 520;
    public double DefaultTargetWidth { get; set; } = 235;

    public Func<double>? GetCurrentWidth { get; set; }
    public Action<double>? ApplyWidth { get; set; }
    public Action<double>? DragCompleted { get; set; }
    public UIElement? CoordinateReference { get; set; }

    public ColumnResizeSplitter()
    {
        Width = 6;
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        HorizontalAlignment = HorizontalAlignment.Right;

        _indicator = new Border
        {
            Width = 2,
            HorizontalAlignment = HorizontalAlignment.Right,
            Opacity = 0,
            Background = (Brush)Application.Current.Resources["SystemControlForegroundAccentBrush"]
        };
        Children.Add(_indicator);

        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);

        PointerEntered += (_, _) => _indicator.Opacity = 0.6;
        PointerExited += (_, _) => { if (!_isDragging) _indicator.Opacity = 0; };
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCaptureLost += OnPointerCaptureLost;
        DoubleTapped += (_, e) =>
        {
            e.Handled = true;
            ApplyWidth?.Invoke(DefaultTargetWidth);
            DragCompleted?.Invoke(DefaultTargetWidth);
        };
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var props = e.GetCurrentPoint(this).Properties;
        if (!props.IsLeftButtonPressed) return;

        _isDragging = true;
        _indicator.Opacity = 1.0;
        _dragStartX = e.GetCurrentPoint(CoordinateReference ?? this).Position.X;
        _dragStartWidth = GetCurrentWidth?.Invoke() ?? DefaultTargetWidth;
        CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging) return;
        var currentX = e.GetCurrentPoint(CoordinateReference ?? this).Position.X;
        var nextWidth = Math.Clamp(_dragStartWidth + (currentX - _dragStartX), MinTargetWidth, MaxTargetWidth);
        ApplyWidth?.Invoke(nextWidth);
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging) return;
        FinishDrag(e.Pointer);
        e.Handled = true;
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging) return;
        FinishDrag(null);
    }

    private void FinishDrag(Pointer? pointer)
    {
        _isDragging = false;
        _indicator.Opacity = 0;
        if (pointer is not null)
        {
            try { ReleasePointerCapture(pointer); } catch { }
        }
        var finalWidth = Math.Clamp(GetCurrentWidth?.Invoke() ?? DefaultTargetWidth, MinTargetWidth, MaxTargetWidth);
        DragCompleted?.Invoke(finalWidth);
    }
}
