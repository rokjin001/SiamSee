using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using SiamCore;
using WF = System.Windows.Forms;
using Point = System.Windows.Point;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Rectangle = System.Windows.Shapes.Rectangle;
using Size = System.Windows.Size;
using Path = System.IO.Path;

namespace SiamCapture;

public partial class MainWindow : Window
{
    private const int HOTKEY_REGION = 9001;
    private const int HOTKEY_WINDOW = 9002;
    private const int HOTKEY_FULL = 9003;

    private BitmapSource? _baseBitmap;
    private SolidColorBrush _activeColor = new((Color)ColorConverter.ConvertFromString("#E53935"));
    private bool _isDrawing;
    private Point _drawStart;
    private UIElement? _currentElement;
    private Polyline? _currentPolyline;
    private readonly Stack<UIElement> _undoStack = new();

    private WF.NotifyIcon? _trayIcon;
    private HwndSource? _hwndSource;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += MainWindow_Loaded;
        Closed += MainWindow_Closed;
        SetupTrayIcon();
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        var helper = new WindowInteropHelper(this);
        _hwndSource = HwndSource.FromHwnd(helper.Handle);
        _hwndSource?.AddHook(WndProc);

        // Register global hotkeys: Ctrl+Shift+A (0x41), W (0x57), F (0x46)
        Win32Capture.RegisterHotKey(helper.Handle, HOTKEY_REGION, Win32Capture.MOD_CONTROL | Win32Capture.MOD_SHIFT, 0x41);
        Win32Capture.RegisterHotKey(helper.Handle, HOTKEY_WINDOW, Win32Capture.MOD_CONTROL | Win32Capture.MOD_SHIFT, 0x57);
        Win32Capture.RegisterHotKey(helper.Handle, HOTKEY_FULL, Win32Capture.MOD_CONTROL | Win32Capture.MOD_SHIFT, 0x46);
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        var helper = new WindowInteropHelper(this);
        Win32Capture.UnregisterHotKey(helper.Handle, HOTKEY_REGION);
        Win32Capture.UnregisterHotKey(helper.Handle, HOTKEY_WINDOW);
        Win32Capture.UnregisterHotKey(helper.Handle, HOTKEY_FULL);
        _hwndSource?.RemoveHook(WndProc);
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32Capture.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == HOTKEY_REGION) { _ = CaptureRegionAsync(); handled = true; }
            else if (id == HOTKEY_WINDOW) { _ = CaptureWindowAsync(); handled = true; }
            else if (id == HOTKEY_FULL) { _ = CaptureFullAsync(); handled = true; }
        }
        return IntPtr.Zero;
    }

    private void SetupTrayIcon()
    {
        _trayIcon = new WF.NotifyIcon
        {
            Text = "샴캡쳐 (SiamCapture) — Ctrl+Shift+A",
            Visible = true
        };
        try
        {
            string exePath = Environment.ProcessPath ?? "";
            if (!string.IsNullOrEmpty(exePath))
                _trayIcon.Icon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
        }
        catch { }

        var menu = new WF.ContextMenuStrip();
        menu.Items.Add("✂️ 직접 지정 캡쳐 (Ctrl+Shift+A)", null, (_, _) => Dispatcher.Invoke(() => _ = CaptureRegionAsync()));
        menu.Items.Add("🪟 현재 창 캡쳐 (Ctrl+Shift+W)", null, (_, _) => Dispatcher.Invoke(() => _ = CaptureWindowAsync()));
        menu.Items.Add("🖥️ 전체 화면 캡쳐 (Ctrl+Shift+F)", null, (_, _) => Dispatcher.Invoke(() => _ = CaptureFullAsync()));
        menu.Items.Add(new WF.ToolStripSeparator());
        menu.Items.Add("열기", null, (_, _) => Dispatcher.Invoke(RestoreFromTray));
        menu.Items.Add("종료", null, (_, _) => Dispatcher.Invoke(Close));
        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(RestoreFromTray);
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void BtnMinimizeToTray_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        _trayIcon?.ShowBalloonTip(1500, "샴캡쳐", "트레이에서 대기 중입니다. Ctrl+Shift+A로 바로 캡쳐하세요!", WF.ToolTipIcon.None);
    }

    // ==================== CAPTURE MODES ====================

    private async Task CaptureRegionAsync(int delayMs = 180)
    {
        Hide();
        await Task.Delay(delayMs);

        var full = Win32Capture.CaptureFullScreen();
        if (full == null) { RestoreFromTray(); return; }

        var overlay = new RegionOverlayWindow(full);
        if (overlay.ShowDialog() == true && overlay.CapturedResult != null)
        {
            LoadCapturedBitmap(overlay.CapturedResult, "영역 캡쳐 완료! 🐾");
        }
        RestoreFromTray();
    }

    private async Task CaptureWindowAsync(int delayMs = 220)
    {
        Hide();
        await Task.Delay(delayMs);

        var bmp = Win32Capture.CaptureForegroundWindow();
        RestoreFromTray();
        if (bmp != null) LoadCapturedBitmap(bmp, "창 캡쳐 완료! 🪟");
    }

    private async Task CaptureFullAsync(int delayMs = 200)
    {
        Hide();
        await Task.Delay(delayMs);

        var bmp = Win32Capture.CaptureFullScreen();
        RestoreFromTray();
        if (bmp != null) LoadCapturedBitmap(bmp, "전체 화면 캡쳐 완료! 🖥️");
    }

    private void LoadCapturedBitmap(BitmapSource bmp, string statusMsg)
    {
        _baseBitmap = bmp;
        CapturedImage.Source = bmp;
        CaptureSurface.Width = bmp.PixelWidth;
        CaptureSurface.Height = bmp.PixelHeight;
        AnnotationCanvas.Width = bmp.PixelWidth;
        AnnotationCanvas.Height = bmp.PixelHeight;
        AnnotationCanvas.Children.Clear();
        _undoStack.Clear();

        WelcomeOverlay.Visibility = Visibility.Collapsed;
        EditorScroll.Visibility = Visibility.Visible;

        System.Windows.Clipboard.SetImage(bmp);
        TxtStatus.Text = $"{statusMsg} (클립보드에 자동 복사됨)";
        TxtImageInfo.Text = $"{bmp.PixelWidth} × {bmp.PixelHeight} px";
    }

    private void BtnCaptureRegion_Click(object sender, RoutedEventArgs e) => _ = CaptureRegionAsync();
    private void BtnCaptureWindow_Click(object sender, RoutedEventArgs e) => _ = CaptureWindowAsync();
    private void BtnCaptureFull_Click(object sender, RoutedEventArgs e) => _ = CaptureFullAsync();
    private void BtnCaptureDelay_Click(object sender, RoutedEventArgs e) => _ = CaptureRegionAsync(3000);

    // ==================== ANNOTATION DRAWING ====================

    private double CurrentStrokeWidth =>
        CmbStroke.SelectedItem is ComboBoxItem item && double.TryParse(item.Tag?.ToString(), out double v) ? v : 4;

    private void ColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string hex)
        {
            _activeColor = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            TxtStatus.Text = $"선택 색상: {hex}";
        }
    }

    private void AnnotationCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_baseBitmap == null) return;
        _drawStart = e.GetPosition(AnnotationCanvas);

        if (ToolText.IsChecked == true)
        {
            var tb = new System.Windows.Controls.TextBox
            {
                Text = "메모 입력",
                FontSize = Math.Max(14, CurrentStrokeWidth * 4),
                FontWeight = FontWeights.Bold,
                Foreground = _activeColor,
                Background = new SolidColorBrush(Color.FromArgb(180, 255, 255, 255)),
                BorderBrush = _activeColor,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(4, 2, 4, 2)
            };
            tb.LostFocus += (_, _) =>
            {
                tb.Background = Brushes.Transparent;
                tb.BorderThickness = new Thickness(0);
            };
            Canvas.SetLeft(tb, _drawStart.X);
            Canvas.SetTop(tb, _drawStart.Y);
            AnnotationCanvas.Children.Add(tb);
            _undoStack.Push(tb);
            tb.Focus();
            tb.SelectAll();
            return;
        }

        _isDrawing = true;
        AnnotationCanvas.CaptureMouse();

        if (ToolPen.IsChecked == true || ToolHighlighter.IsChecked == true)
        {
            bool isHi = ToolHighlighter.IsChecked == true;
            var poly = new Polyline
            {
                Stroke = isHi
                    ? new SolidColorBrush(Color.FromArgb(110, _activeColor.Color.R, _activeColor.Color.G, _activeColor.Color.B))
                    : _activeColor,
                StrokeThickness = isHi ? CurrentStrokeWidth * 3.5 : CurrentStrokeWidth,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            poly.Points.Add(_drawStart);
            _currentPolyline = poly;
            _currentElement = poly;
            AnnotationCanvas.Children.Add(poly);
        }
        else if (ToolRect.IsChecked == true)
        {
            var rect = new Rectangle { Stroke = _activeColor, StrokeThickness = CurrentStrokeWidth, RadiusX = 3, RadiusY = 3 };
            Canvas.SetLeft(rect, _drawStart.X);
            Canvas.SetTop(rect, _drawStart.Y);
            _currentElement = rect;
            AnnotationCanvas.Children.Add(rect);
        }
        else if (ToolEllipse.IsChecked == true)
        {
            var ell = new Ellipse { Stroke = _activeColor, StrokeThickness = CurrentStrokeWidth };
            Canvas.SetLeft(ell, _drawStart.X);
            Canvas.SetTop(ell, _drawStart.Y);
            _currentElement = ell;
            AnnotationCanvas.Children.Add(ell);
        }
        else if (ToolArrow.IsChecked == true)
        {
            var path = new System.Windows.Shapes.Path
            {
                Stroke = _activeColor,
                Fill = _activeColor,
                StrokeThickness = CurrentStrokeWidth,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            _currentElement = path;
            AnnotationCanvas.Children.Add(path);
        }
        else if (ToolMosaic.IsChecked == true)
        {
            var preview = new Rectangle
            {
                Stroke = Brushes.Gray,
                StrokeDashArray = new DoubleCollection { 4, 2 },
                StrokeThickness = 1.5,
                Fill = new SolidColorBrush(Color.FromArgb(60, 0, 0, 0))
            };
            Canvas.SetLeft(preview, _drawStart.X);
            Canvas.SetTop(preview, _drawStart.Y);
            _currentElement = preview;
            AnnotationCanvas.Children.Add(preview);
        }
    }

    private void AnnotationCanvas_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDrawing || _currentElement == null) return;
        Point cur = e.GetPosition(AnnotationCanvas);

        if (_currentPolyline != null)
        {
            _currentPolyline.Points.Add(cur);
        }
        else if (_currentElement is Shape shape && (shape is Rectangle or Ellipse))
        {
            double x = Math.Min(_drawStart.X, cur.X);
            double y = Math.Min(_drawStart.Y, cur.Y);
            Canvas.SetLeft(shape, x);
            Canvas.SetTop(shape, y);
            shape.Width = Math.Abs(cur.X - _drawStart.X);
            shape.Height = Math.Abs(cur.Y - _drawStart.Y);
        }
        else if (_currentElement is System.Windows.Shapes.Path arrowPath)
        {
            arrowPath.Data = BuildArrowGeometry(_drawStart, cur, 10 + CurrentStrokeWidth * 2);
        }
    }

    private void AnnotationCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDrawing) return;
        _isDrawing = false;
        AnnotationCanvas.ReleaseMouseCapture();

        if (ToolMosaic.IsChecked == true && _currentElement is Rectangle preview && _baseBitmap != null)
        {
            AnnotationCanvas.Children.Remove(preview);
            int x = Math.Clamp((int)Canvas.GetLeft(preview), 0, _baseBitmap.PixelWidth - 1);
            int y = Math.Clamp((int)Canvas.GetTop(preview), 0, _baseBitmap.PixelHeight - 1);
            int w = Math.Clamp((int)preview.Width, 1, _baseBitmap.PixelWidth - x);
            int h = Math.Clamp((int)preview.Height, 1, _baseBitmap.PixelHeight - y);

            if (w >= 4 && h >= 4)
            {
                var mosaicImg = CreateMosaicElement(_baseBitmap, new Int32Rect(x, y, w, h), blockSize: 10);
                Canvas.SetLeft(mosaicImg, x);
                Canvas.SetTop(mosaicImg, y);
                AnnotationCanvas.Children.Add(mosaicImg);
                _undoStack.Push(mosaicImg);
            }
        }
        else if (_currentElement != null)
        {
            _undoStack.Push(_currentElement);
        }

        _currentElement = null;
        _currentPolyline = null;
    }

    private static System.Windows.Controls.Image CreateMosaicElement(BitmapSource src, Int32Rect region, int blockSize)
    {
        var cropped = new CroppedBitmap(src, region);
        int smallW = Math.Max(1, region.Width / blockSize);
        int smallH = Math.Max(1, region.Height / blockSize);
        var tiny = new TransformedBitmap(cropped, new ScaleTransform((double)smallW / region.Width, (double)smallH / region.Height));
        tiny.Freeze();

        var img = new System.Windows.Controls.Image
        {
            Source = tiny,
            Width = region.Width,
            Height = region.Height,
            Stretch = Stretch.Fill
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);
        return img;
    }

    private static Geometry BuildArrowGeometry(Point p1, Point p2, double headLen)
    {
        var group = new GeometryGroup();
        group.Children.Add(new LineGeometry(p1, p2));

        double angle = Math.Atan2(p2.Y - p1.Y, p2.X - p1.X);
        double a1 = angle + Math.PI * 0.82;
        double a2 = angle - Math.PI * 0.82;
        Point h1 = new(p2.X + headLen * Math.Cos(a1), p2.Y + headLen * Math.Sin(a1));
        Point h2 = new(p2.X + headLen * Math.Cos(a2), p2.Y + headLen * Math.Sin(a2));

        var fig = new PathFigure { StartPoint = p2, IsClosed = true };
        fig.Segments.Add(new LineSegment(h1, true));
        fig.Segments.Add(new LineSegment(h2, true));
        group.Children.Add(new PathGeometry(new[] { fig }));
        return group;
    }

    // ==================== EXPORT / ACTIONS ====================

    private BitmapSource? RenderFinalBitmap()
    {
        if (_baseBitmap == null) return null;
        int w = _baseBitmap.PixelWidth;
        int h = _baseBitmap.PixelHeight;
        CaptureSurface.Measure(new Size(w, h));
        CaptureSurface.Arrange(new Rect(0, 0, w, h));

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(CaptureSurface);
        rtb.Freeze();
        return rtb;
    }

    private void BtnUndo_Click(object sender, RoutedEventArgs e)
    {
        if (_undoStack.Count > 0)
        {
            var last = _undoStack.Pop();
            AnnotationCanvas.Children.Remove(last);
        }
    }

    private void BtnClearAnnotations_Click(object sender, RoutedEventArgs e)
    {
        AnnotationCanvas.Children.Clear();
        _undoStack.Clear();
    }

    private void BtnCopy_Click(object sender, RoutedEventArgs e)
    {
        var final = RenderFinalBitmap();
        if (final != null)
        {
            System.Windows.Clipboard.SetImage(final);
            TxtStatus.Text = "편집된 이미지를 클립보드에 복사했습니다! 📋";
        }
    }

    private void BtnPin_Click(object sender, RoutedEventArgs e)
    {
        var final = RenderFinalBitmap();
        if (final != null)
        {
            var pin = new PinWindow(final);
            pin.Show();
            TxtStatus.Text = "화면에 고정했습니다! (휠로 크기 조절, 더블클릭으로 닫기) 📌";
        }
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        var final = RenderFinalBitmap();
        if (final == null) return;

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"SiamCapture_{DateTime.Now:yyyyMMdd_HHmmss}.png",
            Filter = "PNG 이미지 (*.png)|*.png|JPEG 이미지 (*.jpg)|*.jpg"
        };
        if (dlg.ShowDialog() == true)
        {
            BitmapEncoder enc = Path.GetExtension(dlg.FileName).Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                ? new JpegBitmapEncoder { QualityLevel = 92 }
                : new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(final));
            using var fs = new FileStream(dlg.FileName, FileMode.Create);
            enc.Save(fs);
            TxtStatus.Text = $"저장 완료: {Path.GetFileName(dlg.FileName)} 💾";
        }
    }

    private void BtnTheme_Click(object sender, RoutedEventArgs e)
    {
        bool nextDark = !ThemeManager.IsDark;
        ThemeManager.ApplyTheme(System.Windows.Application.Current.Resources, nextDark);
        BtnTheme.Content = nextDark ? "☀️ 크림" : "🌙 다크";
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is System.Windows.Controls.TextBox) return;
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        if (ctrl && e.Key == Key.Z) { BtnUndo_Click(sender, e); e.Handled = true; }
        else if (ctrl && e.Key == Key.C) { BtnCopy_Click(sender, e); e.Handled = true; }
        else if (ctrl && e.Key == Key.S) { BtnSave_Click(sender, e); e.Handled = true; }
    }
}
