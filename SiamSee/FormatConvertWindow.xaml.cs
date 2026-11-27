using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using SiamCore;
using SiamSee.Models;

namespace SiamSee;

public partial class FormatConvertWindow : Window
{
    public sealed record PreviewRow(string OriginalName, string TargetName);

    private readonly List<ExplorerItem> _targets;
    private bool _isRunning;
    public int ConvertedCount { get; private set; }

    public FormatConvertWindow(Window? owner, List<ExplorerItem> targets)
    {
        InitializeComponent();
        if (owner != null)
        {
            Owner = owner;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ShowInTaskbar = true;
        }
        _targets = targets.Where(x => x.IsImage && !x.IsZipEntry).ToList();
        TxtFileCountBadge.Text = $"({_targets.Count}개 파일)";
        if (_targets.Count > 0)
            TxtCustomFolder.Text = Path.GetDirectoryName(_targets[0].FullPath) ?? "";

        Loaded += (_, _) =>
        {
            UpdateQualityEnabled();
            RefreshPreviewList();
        };
    }

    private string SelectedExt =>
        (CmbFormat.SelectedItem as ComboBoxItem)?.Tag as string ?? ".png";

    private int SelectedBitDepth =>
        int.TryParse((CmbBitDepth.SelectedItem as ComboBoxItem)?.Tag as string, out int b) ? b : 32;

    private void UpdateQualityEnabled()
    {
        if (QualityPanel == null) return;
        bool isJpg = SelectedExt == ".jpg";
        QualityPanel.IsEnabled = isJpg;
        QualityPanel.Opacity = isJpg ? 1.0 : 0.42;
    }

    private string BuildTargetFileName(ExplorerItem item)
    {
        string stem = Path.GetFileNameWithoutExtension(item.FullPath);
        if (ChkAffix.IsChecked == true && !string.IsNullOrEmpty(TxtAffix.Text))
        {
            stem = RbPrefix.IsChecked == true
                ? TxtAffix.Text + stem
                : stem + TxtAffix.Text;
        }
        return stem + SelectedExt;
    }

    private void RefreshPreviewList()
    {
        if (PreviewListView == null) return;
        AffixPanel.IsEnabled = ChkAffix.IsChecked == true;
        var rows = _targets.Select(x => new PreviewRow(x.DisplayName, BuildTargetFileName(x))).ToList();
        PreviewListView.ItemsSource = rows;
    }

    private void Option_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateQualityEnabled();
        RefreshPreviewList();
    }

    private void SliderQuality_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtQualityVal != null)
            TxtQualityVal.Text = $"{(int)e.NewValue}%";
    }

    private void ChkResize_Changed(object sender, RoutedEventArgs e)
    {
        if (ResizeOptionsPanel == null) return;
        bool on = ChkResize.IsChecked == true;
        ResizeOptionsPanel.IsEnabled = on;
        ResizeOptionsPanel.Opacity = on ? 1.0 : 0.5;
    }

    private void SavePath_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        TxtSubFolder.IsEnabled = RbPathSub.IsChecked == true;
        bool custom = RbPathCustom.IsChecked == true;
        TxtCustomFolder.IsEnabled = custom;
        BtnBrowseFolder.IsEnabled = custom;
    }

    private void BtnBrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "변환된 이미지를 저장할 폴더를 선택하세요" };
        if (Directory.Exists(TxtCustomFolder.Text)) dlg.InitialDirectory = TxtCustomFolder.Text;
        if (dlg.ShowDialog() == true) TxtCustomFolder.Text = dlg.FolderName;
    }

    private async void BtnStart_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning || _targets.Count == 0) return;
        _isRunning = true;
        BtnStart.IsEnabled = false;
        BtnCancel.IsEnabled = false;

        string ext = SelectedExt;
        int bitDepth = SelectedBitDepth;
        int jpgQuality = (int)SliderQuality.Value;
        bool doResize = ChkResize.IsChecked == true;
        bool resizeByPct = RbResizePct.IsChecked == true;
        double pct = double.TryParse(TxtResizePct.Text, out double p) ? Math.Clamp(p, 5, 400) / 100.0 : 0.5;
        int maxW = int.TryParse(TxtResizeWidth.Text, out int w) ? Math.Clamp(w, 16, 16000) : 1920;
        int dupMode = CmbDuplicate.SelectedIndex; // 0: rename, 1: overwrite, 2: skip
        bool deleteOrig = ChkDeleteOrig.IsChecked == true;

        bool pathSub = RbPathSub.IsChecked == true;
        bool pathCustom = RbPathCustom.IsChecked == true;
        string subName = string.IsNullOrWhiteSpace(TxtSubFolder.Text) ? "변환완료" : TxtSubFolder.Text.Trim();
        string customDir = TxtCustomFolder.Text.Trim();

        int done = 0;
        for (int i = 0; i < _targets.Count; i++)
        {
            var item = _targets[i];
            TxtProgressStatus.Text = $"변환 중 ({i + 1} / {_targets.Count}): {item.DisplayName}";
            ConvertProgress.Value = (double)i / _targets.Count * 100.0;

            string srcDir = Path.GetDirectoryName(item.FullPath)!;
            string outDir = pathCustom && !string.IsNullOrEmpty(customDir)
                ? customDir
                : pathSub ? Path.Combine(srcDir, subName) : srcDir;

            try
            {
                Directory.CreateDirectory(outDir);
                string targetFileName = BuildTargetFileName(item);
                string outPath = Path.Combine(outDir, targetFileName);

                if (File.Exists(outPath))
                {
                    if (dupMode == 2) continue; // skip
                    if (dupMode == 0)
                    {
                        string stem = Path.GetFileNameWithoutExtension(targetFileName);
                        int n = 1;
                        while (File.Exists(outPath))
                            outPath = Path.Combine(outDir, $"{stem} ({n++}){ext}");
                    }
                }

                var bmp = await ThumbnailService.LoadFullImageAsync(item.FullPath, CancellationToken.None);
                if (bmp == null) continue;

                await Task.Run(() =>
                {
                    BitmapSource work = bmp;

                    // Optional resize
                    if (doResize && work.PixelWidth > 0)
                    {
                        double scale = resizeByPct ? pct : Math.Min(1.0, (double)maxW / work.PixelWidth);
                        if (Math.Abs(scale - 1.0) > 0.005)
                        {
                            var scaled = new TransformedBitmap(work, new ScaleTransform(scale, scale));
                            scaled.Freeze();
                            work = scaled;
                        }
                    }

                    // Bit depth / background conversion
                    if (bitDepth == 8)
                    {
                        var gray = new FormatConvertedBitmap(work, PixelFormats.Gray8, null, 0);
                        gray.Freeze();
                        work = gray;
                    }
                    else if (bitDepth == 24 || ext is ".jpg" or ".bmp")
                    {
                        // Flatten transparency onto crisp white background
                        var dv = new DrawingVisual();
                        using (var dc = dv.RenderOpen())
                        {
                            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, work.PixelWidth, work.PixelHeight));
                            dc.DrawImage(work, new Rect(0, 0, work.PixelWidth, work.PixelHeight));
                        }
                        var rtb = new RenderTargetBitmap(work.PixelWidth, work.PixelHeight, 96, 96, PixelFormats.Pbgra32);
                        rtb.Render(dv);
                        var bgr24 = new FormatConvertedBitmap(rtb, PixelFormats.Bgr24, null, 0);
                        bgr24.Freeze();
                        work = bgr24;
                    }

                    BitmapEncoder enc = ext switch
                    {
                        ".jpg" => new JpegBitmapEncoder { QualityLevel = jpgQuality },
                        ".bmp" => new BmpBitmapEncoder(),
                        ".tif" => new TiffBitmapEncoder(),
                        ".gif" => new GifBitmapEncoder(),
                        _ => new PngBitmapEncoder()
                    };
                    enc.Frames.Add(BitmapFrame.Create(work));
                    using var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write);
                    enc.Save(fs);
                });

                done++;

                if (deleteOrig && !outPath.Equals(item.FullPath, StringComparison.OrdinalIgnoreCase))
                    SiamDialog.SendToRecycleBin(item.FullPath);
            }
            catch { }
        }

        ConvertProgress.Value = 100;
        ConvertedCount = done;
        DialogResult = true;
        Close();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        DialogResult = false;
        Close();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !_isRunning)
        {
            DialogResult = false;
            Close();
        }
    }
}
