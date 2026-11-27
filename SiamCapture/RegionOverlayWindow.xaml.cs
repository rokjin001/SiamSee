using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Point = System.Windows.Point;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace SiamCapture;

public partial class RegionOverlayWindow : Window
{
    private readonly BitmapSource _fullBitmap;
    private Point _startPt;
    private bool _selecting;

    public BitmapSource? CapturedResult { get; private set; }

    public RegionOverlayWindow(BitmapSource fullBitmap)
    {
        InitializeComponent();
        _fullBitmap = fullBitmap;
        BgScreenshot.Source = fullBitmap;

        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
        FullScreenGeom.Rect = new Rect(0, 0, Width, Height);
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _startPt = e.GetPosition(this);
        _selecting = true;
        HintBadge.Visibility = Visibility.Collapsed;
        SelectionFrame.Visibility = Visibility.Visible;
        SizeBadge.Visibility = Visibility.Visible;
        CaptureMouse();
        UpdateSelection(_startPt);
    }

    private void Window_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_selecting) return;
        UpdateSelection(e.GetPosition(this));
    }

    private void Window_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_selecting) return;
        _selecting = false;
        ReleaseMouseCapture();

        var rect = ComputeRect(_startPt, e.GetPosition(this));
        if (rect.Width >= 4 && rect.Height >= 4)
        {
            double scaleX = _fullBitmap.PixelWidth / Width;
            double scaleY = _fullBitmap.PixelHeight / Height;

            int px = Math.Clamp((int)Math.Round(rect.X * scaleX), 0, _fullBitmap.PixelWidth - 1);
            int py = Math.Clamp((int)Math.Round(rect.Y * scaleY), 0, _fullBitmap.PixelHeight - 1);
            int pw = Math.Clamp((int)Math.Round(rect.Width * scaleX), 1, _fullBitmap.PixelWidth - px);
            int ph = Math.Clamp((int)Math.Round(rect.Height * scaleY), 1, _fullBitmap.PixelHeight - py);

            var cropped = new CroppedBitmap(_fullBitmap, new Int32Rect(px, py, pw, ph));
            cropped.Freeze();
            CapturedResult = cropped;
            DialogResult = true;
        }
        else
        {
            DialogResult = false;
        }
        Close();
    }

    private void UpdateSelection(Point cur)
    {
        var rect = ComputeRect(_startPt, cur);
        SelectionGeom.Rect = rect;

        Canvas.SetLeft(SelectionFrame, rect.X);
        Canvas.SetTop(SelectionFrame, rect.Y);
        SelectionFrame.Width = rect.Width;
        SelectionFrame.Height = rect.Height;

        double scaleX = _fullBitmap.PixelWidth / Width;
        double scaleY = _fullBitmap.PixelHeight / Height;
        TxtSizeBadge.Text = $"{(int)Math.Round(rect.Width * scaleX)} × {(int)Math.Round(rect.Height * scaleY)} px";

        Canvas.SetLeft(SizeBadge, rect.X);
        Canvas.SetTop(SizeBadge, Math.Max(8, rect.Y - 30));
    }

    private static Rect ComputeRect(Point a, Point b) =>
        new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { DialogResult = false; Close(); }
    }

    private void Window_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
