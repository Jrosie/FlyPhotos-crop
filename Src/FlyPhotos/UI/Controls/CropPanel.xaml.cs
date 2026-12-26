#nullable enable
using System;
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using FlyPhotos.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using NLog;

namespace FlyPhotos.UI.Controls;

/// <summary>The full-window crop screen: the photo, a draggable box, ratio presets and save buttons.</summary>
public sealed partial class CropPanel : UserControl
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private const double StageMargin = 16;      // space around the photo, for the handles
    private const double HandleSize = 12;
    private const double GrabRange = 18;    // how close the pointer must be to grab an edge
    private const double MinBoxOnScreen = 24;

    private readonly Rectangle[] _shades = new Rectangle[4];
    private readonly Rectangle[] _thirds = new Rectangle[4];
    private readonly Rectangle[] _handles = new Rectangle[8];
    private readonly Rectangle _outline;

    private CropSource? _source;
    private byte[] _preview = [];
    private int _previewWidth, _previewHeight;
    private int _quarterTurns;
    private CropBox _box;
    private Rect _shown;                    // where the photo is drawn on the stage
    private bool _allowReplace;
    private bool _busy;

    private CropHandle _dragging = CropHandle.None;
    private CropBox _dragStartBox;
    private Point _dragStartPoint;

    public bool IsOpen => Visibility == Visibility.Visible;

    /// <summary>Raised after the screen closes. The path is the file written, or null when cancelled.</summary>
    internal event Action<string?, bool>? Closed;

    // The image's size as currently turned.
    private int ImageWidth => (_quarterTurns & 1) == 0 ? _source!.Width : _source!.Height;
    private int ImageHeight => (_quarterTurns & 1) == 0 ? _source!.Height : _source!.Width;

    public CropPanel()
    {
        InitializeComponent();

        for (var i = 0; i < _shades.Length; i++)
            _shades[i] = AddShape(new Rectangle { Fill = new SolidColorBrush(ColorHelper.FromArgb(150, 0, 0, 0)) });
        for (var i = 0; i < _thirds.Length; i++)
            _thirds[i] = AddShape(new Rectangle { Fill = new SolidColorBrush(ColorHelper.FromArgb(110, 255, 255, 255)) });
        _outline = AddShape(new Rectangle { Stroke = new SolidColorBrush(Colors.White), StrokeThickness = 1.5 });
        for (var i = 0; i < _handles.Length; i++)
            _handles[i] = AddShape(new Rectangle
            {
                Width = HandleSize, Height = HandleSize, Fill = new SolidColorBrush(Colors.White),
                RadiusX = 6, RadiusY = 6
            });
    }

    private Rectangle AddShape(Rectangle shape)
    {
        shape.IsHitTestVisible = false;
        Stage.Children.Add(shape);
        return shape;
    }

    // ---------------------------------------------------------------- open and close

    /// <summary>Loads the file and shows the crop screen. Throws if Windows can't read the image.</summary>
    internal async Task OpenAsync(string path, bool allowReplace)
    {
        var source = await CropImageService.LoadAsync(path);
        _source = source;
        _allowReplace = allowReplace && source.CanReplace;
        _preview = source.Preview;
        _previewWidth = source.PreviewWidth;
        _previewHeight = source.PreviewHeight;
        _quarterTurns = 0;
        _dragging = CropHandle.None;

        await ShowPreviewAsync();
        Status.Text = _allowReplace ? "" : "This file can only be saved as a copy.";
        SetBusy(false);
        Visibility = Visibility.Visible;
        Ratio.SelectedIndex = 0;
        ResetBox();
        UpdateLayout();
        SaveCopyButton.Focus(FocusState.Programmatic);
    }

    /// <summary>Closes without saving. Ignored while a save is running.</summary>
    internal void Cancel()
    {
        if (!_busy) Finish(null, false);
    }

    private void Finish(string? savedPath, bool replaced)
    {
        Visibility = Visibility.Collapsed;
        Picture.Source = null;
        _source = null;
        _preview = [];
        Closed?.Invoke(savedPath, replaced);
    }

    private async Task ShowPreviewAsync()
    {
        var bitmap = SoftwareBitmap.CreateCopyFromBuffer(_preview.AsBuffer(), BitmapPixelFormat.Bgra8,
            _previewWidth, _previewHeight, BitmapAlphaMode.Premultiplied);
        var imageSource = new SoftwareBitmapSource();
        await imageSource.SetBitmapAsync(bitmap);
        Picture.Source = imageSource;
    }

    // ---------------------------------------------------------------- layout

    private void Stage_SizeChanged(object sender, SizeChangedEventArgs e) => LayoutStage();

    private void LayoutStage()
    {
        if (_source == null) return;
        var availableWidth = Math.Max(1, Stage.ActualWidth - 2 * StageMargin);
        var availableHeight = Math.Max(1, Stage.ActualHeight - 2 * StageMargin);
        var scale = Math.Min(availableWidth / ImageWidth, availableHeight / ImageHeight);
        double width = ImageWidth * scale, height = ImageHeight * scale;
        _shown = new Rect((Stage.ActualWidth - width) / 2, (Stage.ActualHeight - height) / 2, width, height);
        Place(Picture, _shown.X, _shown.Y, width, height);
        DrawBox();
    }

    private Rect BoxOnScreen()
    {
        var scale = _shown.Width / ImageWidth;
        return new Rect(_shown.X + _box.X * scale, _shown.Y + _box.Y * scale, _box.Width * scale, _box.Height * scale);
    }

    private void DrawBox()
    {
        if (_source == null || _shown.Width <= 0) return;
        var b = BoxOnScreen();

        Place(_shades[0], _shown.X, _shown.Y, _shown.Width, b.Y - _shown.Y);
        Place(_shades[1], _shown.X, b.Bottom, _shown.Width, _shown.Bottom - b.Bottom);
        Place(_shades[2], _shown.X, b.Y, b.X - _shown.X, b.Height);
        Place(_shades[3], b.Right, b.Y, _shown.Right - b.Right, b.Height);

        Place(_thirds[0], b.X + b.Width / 3, b.Y, 1, b.Height);
        Place(_thirds[1], b.X + b.Width * 2 / 3, b.Y, 1, b.Height);
        Place(_thirds[2], b.X, b.Y + b.Height / 3, b.Width, 1);
        Place(_thirds[3], b.X, b.Y + b.Height * 2 / 3, b.Width, 1);
        Place(_outline, b.X, b.Y, b.Width, b.Height);

        var i = 0;
        for (var row = 0; row < 3; row++)
        for (var column = 0; column < 3; column++)
        {
            if (row == 1 && column == 1) continue;
            Canvas.SetLeft(_handles[i], b.X + b.Width * column / 2 - HandleSize / 2);
            Canvas.SetTop(_handles[i], b.Y + b.Height * row / 2 - HandleSize / 2);
            i++;
        }

        var pixels = CropGeometry.ToPixels(_box, ImageWidth, ImageHeight);
        ToolTipService.SetToolTip(SaveCopyButton, $"{pixels.Width} x {pixels.Height} pixels");
    }

    private static void Place(FrameworkElement element, double x, double y, double width, double height)
    {
        Canvas.SetLeft(element, x);
        Canvas.SetTop(element, y);
        element.Width = Math.Max(0, width);
        element.Height = Math.Max(0, height);
    }

    // ---------------------------------------------------------------- dragging

    private CropHandle HitTest(Point p)
    {
        var b = BoxOnScreen();
        if (p.X < b.X - GrabRange || p.X > b.Right + GrabRange || p.Y < b.Y - GrabRange || p.Y > b.Bottom + GrabRange)
            return CropHandle.None;

        var handle = CropHandle.None;
        double toLeft = Math.Abs(p.X - b.X), toRight = Math.Abs(p.X - b.Right);
        double toTop = Math.Abs(p.Y - b.Y), toBottom = Math.Abs(p.Y - b.Bottom);
        if (Math.Min(toLeft, toRight) <= GrabRange) handle |= toLeft < toRight ? CropHandle.Left : CropHandle.Right;
        if (Math.Min(toTop, toBottom) <= GrabRange) handle |= toTop < toBottom ? CropHandle.Top : CropHandle.Bottom;
        return handle == CropHandle.None ? CropHandle.Move : handle;
    }

    private void Stage_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_source == null || _busy) return;
        var point = e.GetCurrentPoint(Stage);
        if (!point.Properties.IsLeftButtonPressed) return;
        _dragging = HitTest(point.Position);
        if (_dragging == CropHandle.None) return;
        _dragStartBox = _box;
        _dragStartPoint = point.Position;
        Stage.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void Stage_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_source == null || _dragging == CropHandle.None || _shown.Width <= 0) return;
        var p = e.GetCurrentPoint(Stage).Position;
        var scale = _shown.Width / ImageWidth;
        var move = _dragging == CropHandle.Move;
        var x = (p.X - (move ? _dragStartPoint.X : _shown.X)) / scale;
        var y = (p.Y - (move ? _dragStartPoint.Y : _shown.Y)) / scale;
        _box = CropGeometry.Drag(_dragStartBox, _dragging, x, y, ImageWidth, ImageHeight, CurrentRatio(),
            MinBoxOnScreen / scale);
        DrawBox();
        e.Handled = true;
    }

    private void Stage_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragging == CropHandle.None) return;
        _dragging = CropHandle.None;
        Stage.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    // ---------------------------------------------------------------- toolbar

    private double CurrentRatio()
    {
        var tag = (Ratio.SelectedItem as ComboBoxItem)?.Tag as string;
        if (tag == "original") return (double)ImageWidth / ImageHeight;
        var parts = tag?.Split(':');
        return parts is { Length: 2 }
            ? double.Parse(parts[0], CultureInfo.InvariantCulture) / double.Parse(parts[1], CultureInfo.InvariantCulture)
            : 0;
    }

    private void ResetBox()
    {
        if (_source == null) return;
        _box = CropGeometry.Largest(ImageWidth, ImageHeight, CurrentRatio());
        LayoutStage();
    }

    private void Ratio_SelectionChanged(object sender, SelectionChangedEventArgs e) => ResetBox();

    private async void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (_quarterTurns != 0) await TurnAsync(4 - _quarterTurns);
        Ratio.SelectedIndex = 0;
        ResetBox();
    }

    private async void RotateLeft_Click(object sender, RoutedEventArgs e) => await TurnAsync(3);

    private async void RotateRight_Click(object sender, RoutedEventArgs e) => await TurnAsync(1);

    private async Task TurnAsync(int turns)
    {
        if (_source == null || _busy) return;
        try
        {
            SetBusy(true);
            _preview = CropGeometry.Rotate(_preview, _previewWidth, _previewHeight, turns);
            if ((turns & 1) == 1) (_previewWidth, _previewHeight) = (_previewHeight, _previewWidth);
            _quarterTurns = (_quarterTurns + turns) & 3;
            await ShowPreviewAsync();
            ResetBox();
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Crop rotate failed");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void SaveCopy_Click(object sender, RoutedEventArgs e) => await SaveAsync(false);

    private async void Replace_Click(object sender, RoutedEventArgs e)
    {
        ReplaceFlyout.Hide();
        await SaveAsync(true);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Cancel();

    private async Task SaveAsync(bool replace)
    {
        if (_source == null || _busy) return;
        try
        {
            SetBusy(true);
            Status.Text = "Saving...";
            var box = CropGeometry.ToPixels(_box, ImageWidth, ImageHeight);
            var path = await CropImageService.SaveAsync(_source, _quarterTurns, box, replace);
            SetBusy(false);
            Finish(path, replace);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Saving the cropped photo failed");
            Status.Text = $"Couldn't save: {ex.Message}";
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        foreach (var child in Toolbar.Children)
            if (child is Control control)
                control.IsEnabled = !busy && (control != ReplaceButton || _allowReplace);
    }
}
