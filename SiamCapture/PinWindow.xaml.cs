using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace SiamCapture;

public partial class PinWindow : Window
{
    private readonly BitmapSource _source;
    private double _scale = 1.0;

    public PinWindow(BitmapSource source)
    {
        InitializeComponent();
        _source = source;
        PinImage.Source = source;
        PinImage.Width = Math.Min(source.PixelWidth, 900);
        PinImage.Height = PinImage.Width * source.PixelHeight / Math.Max(1, source.PixelWidth);
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { Close(); return; }
        DragMove();
    }

    private void Window_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        _scale = Math.Clamp(_scale * (e.Delta > 0 ? 1.1 : 0.9), 0.25, 3.0);
        PinImage.Width = Math.Min(_source.PixelWidth, 900) * _scale;
        PinImage.Height = PinImage.Width * _source.PixelHeight / Math.Max(1, _source.PixelWidth);
    }

    private void BtnCopy_Click(object sender, RoutedEventArgs e) => System.Windows.Clipboard.SetImage(_source);
    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
