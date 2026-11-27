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

public partial class ImageResizeWindow : Window
{
    public sealed record PreviewRow(string OriginalName, string TargetName);

    private readonly List<ExplorerItem> _targets;
    private bool _isRunning;
    private bool _suppressPctSync;
    public int ResizedCount { get; private set; }

    public ImageResizeWindow(Window? owner, List<ExplorerItem> targets)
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
            UpdateModePanels();
            RefreshPreviewList();
        };
    }

    private string ResolveTargetExt(ExplorerItem item)
    {
        if (RbTargetKb?.IsChecked == true) return ".jpg";
        string tag = (CmbFormat?.SelectedItem as ComboBoxItem)?.Tag as string ?? "keep";
        if (tag != "keep") return tag;

        string orig = item.Extension.ToLowerInvariant();
        return orig is ".jpg" or ".jpeg" or ".png" or ".bmp" or ".tif" or ".tiff" ? orig : ".png";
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
        return stem + ResolveTargetExt(item);
    }

    private void UpdateModePanels()
    {
        if (!IsLoaded) return;
        SetPanelActive(PanelPercent, RbPercent.IsChecked == true);
        SetPanelActive(PanelResolution, RbResolution.IsChecked == true);
        SetPanelActive(PanelAxis, RbAxis.IsChecked == true);
        SetPanelActive(PanelTargetKb, RbTargetKb.IsChecked == true);
    }

    private static void SetPanelActive(UIElement panel, bool active)
    {
        panel.IsEnabled = active;
        panel.Opacity = active ? 1.0 : 0.45;
    }

    private void RefreshPreviewList()
    {
        if (PreviewListView == null) return;
        AffixPanel.IsEnabled = ChkAffix.IsChecked == true;
        PreviewListView.ItemsSource = _targets.Select(x => new PreviewRow(x.DisplayName, BuildTargetFileName(x))).ToList();
    }

    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateModePanels();
        RefreshPreviewList();
    }

    private void Option_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        RefreshPreviewList();
    }

    private void SliderPercent_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressPctSync || TxtPercent == null) return;
        _suppressPctSync = true;
        TxtPercent.Text = ((int)e.NewValue).ToString();
        _suppressPctSync = false;
    }

    private void TxtPercent_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressPctSync || SliderPercent == null) return;
        if (int.TryParse(TxtPercent.Text, out int v))
        {
            _suppressPctSync = true;
            SliderPercent.Value = Math.Clamp(v, 5, 300);
            _suppressPctSync = false;
        }
    }

    private void SliderQuality_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtQualityVal != null)
            TxtQualityVal.Text = $"{(int)e.NewValue}%";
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
        var dlg = new OpenFolderDialog { Title = "크기 변경된 이미지를 저장할 폴더를 선택하세요" };
        if (Directory.Exists(TxtCustomFolder.Text)) dlg.InitialDirectory = TxtCustomFolder.Text;
        if (dlg.ShowDialog() == true) TxtCustomFolder.Text = dlg.FolderName;
    }

    private async void BtnStart_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning || _targets.Count == 0) return;
        _isRunning = true;
        BtnStart.IsEnabled = false;
        BtnCancel.IsEnabled = false;

        int mode = RbPercent.IsChecked == true ? 0
                 : RbResolution.IsChecked == true ? 1
                 : RbAxis.IsChecked == true ? 2 : 3;

        double pct = double.TryParse(TxtPercent.Text, out double p) ? Math.Clamp(p, 5, 400) / 100.0 : 0.5;
        int reqW = int.TryParse(TxtWidth.Text, out int w) ? Math.Clamp(w, 8, 16000) : 1280;
        int reqH = int.TryParse(TxtHeight.Text, out int h) ? Math.Clamp(h, 8, 16000) : 720;
        bool keepAspect = ChkKeepAspect.IsChecked == true;
        int axisMode = CmbAxis.SelectedIndex; // 0: long, 1: short, 2: width, 3: height
        int axisPx = int.TryParse(TxtAxisPx.Text, out int ap) ? Math.Clamp(ap, 8, 16000) : 1280;
        long targetBytes = (int.TryParse(TxtTargetKb.Text, out int kb) ? Math.Clamp(kb, 10, 50000) : 500) * 1024L;

        int jpgQuality = (int)SliderQuality.Value;
        int dupMode = CmbDuplicate.SelectedIndex; // 0: rename, 1: overwrite, 2: skip
        bool deleteOrig = ChkDeleteOrig.IsChecked == true;

        bool pathSub = RbPathSub.IsChecked == true;
        bool pathCustom = RbPathCustom.IsChecked == true;
        string subName = string.IsNullOrWhiteSpace(TxtSubFolder.Text) ? "크기변경" : TxtSubFolder.Text.Trim();
        string customDir = TxtCustomFolder.Text.Trim();

        int done = 0;
        for (int i = 0; i < _targets.Count; i++)
        {
            var item = _targets[i];
            TxtProgressStatus.Text = $"크기 변경 중 ({i + 1} / {_targets.Count}): {item.DisplayName}";
            ResizeProgress.Value = (double)i / _targets.Count * 100.0;

            string srcDir = Path.GetDirectoryName(item.FullPath)!;
            string outDir = pathCustom && !string.IsNullOrEmpty(customDir)
                ? customDir
                : pathSub ? Path.Combine(srcDir, subName) : srcDir;

            try
            {
                Directory.CreateDirectory(outDir);
                string ext = ResolveTargetExt(item);
                string targetFileName = BuildTargetFileName(item);
                string outPath = Path.Combine(outDir, targetFileName);

                if (File.Exists(outPath))
                {
                    if (dupMode == 2) continue;
                    if (dupMode == 0)
                    {
                        string stem = Path.GetFileNameWithoutExtension(targetFileName);
                        int n = 1;
                        while (File.Exists(outPath))
                            outPath = Path.Combine(outDir, $"{stem} ({n++}){ext}");
                    }
                }

                var bmp = await ThumbnailService.LoadFullImageAsync(item.FullPath, CancellationToken.None);
                if (bmp == null || bmp.PixelWidth <= 0 || bmp.PixelHeight <= 0) continue;

                await Task.Run(() =>
                {
                    if (mode == 3)
                    {
                        SaveWithTargetBytes(bmp, outPath, targetBytes);
                        return;
                    }

                    double sx, sy;
                    if (mode == 0)
                    {
                        sx = sy = pct;
                    }
                    else if (mode == 1)
                    {
                        if (keepAspect)
                        {
                            double s = Math.Min((double)reqW / bmp.PixelWidth, (double)reqH / bmp.PixelHeight);
                            sx = sy = s;
                        }
                        else
                        {
                            sx = (double)reqW / bmp.PixelWidth;
                            sy = (double)reqH / bmp.PixelHeight;
                        }
                    }
                    else
                    {
                        double s = axisMode switch
                        {
                            0 => (double)axisPx / Math.Max(bmp.PixelWidth, bmp.PixelHeight),
                            1 => (double)axisPx / Math.Min(bmp.PixelWidth, bmp.PixelHeight),
                            2 => (double)axisPx / bmp.PixelWidth,
                            _ => (double)axisPx / bmp.PixelHeight
                        };
                        sx = sy = s;
                    }

                    BitmapSource work = bmp;
                    if (Math.Abs(sx - 1.0) > 0.002 || Math.Abs(sy - 1.0) > 0.002)
                    {
                        var tb = new TransformedBitmap(work, new ScaleTransform(sx, sy));
                        tb.Freeze();
                        work = tb;
                    }

                    ImageToolsHelper.SaveBitmapWithFormat(work, outPath, jpgQuality);
                });

                done++;
                if (deleteOrig && !outPath.Equals(item.FullPath, StringComparison.OrdinalIgnoreCase))
                    SiamDialog.SendToRecycleBin(item.FullPath);
            }
            catch { }
        }

        ResizeProgress.Value = 100;
        ResizedCount = done;
        if (Owner == null)
        {
            SiamDialog.ShowInfo(this, "크기 변경 완료", $"{done}개 이미지 크기 변경을 완료했어요! 📐", SiamDialogMood.Info);
            Close();
        }
        else
        {
            DialogResult = true;
            Close();
        }
    }

    private static void SaveWithTargetBytes(BitmapSource src, string outPath, long maxBytes)
    {
        BitmapSource current = ImageToolsHelper.FlattenToBgr24(src);
        double scale = 1.0;

        for (int attempt = 0; attempt < 8; attempt++)
        {
            BitmapSource candidate = current;
            if (scale < 0.995)
            {
                var tb = new TransformedBitmap(current, new ScaleTransform(scale, scale));
                tb.Freeze();
                candidate = tb;
            }

            // Binary search JPG quality between 20 and 95
            int lo = 20, hi = 95, bestQ = -1;
            byte[]? bestBuf = null;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                byte[] buf = EncodeJpegToBytes(candidate, mid);
                if (buf.Length <= maxBytes)
                {
                    bestQ = mid;
                    bestBuf = buf;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            if (bestBuf != null && bestQ >= 35)
            {
                File.WriteAllBytes(outPath, bestBuf);
                return;
            }

            if (bestBuf != null && attempt == 7)
            {
                File.WriteAllBytes(outPath, bestBuf);
                return;
            }

            // Reduce dimensions proportionally and retry
            scale *= 0.78;
            if (current.PixelWidth * scale < 64 || current.PixelHeight * scale < 64)
            {
                File.WriteAllBytes(outPath, bestBuf ?? EncodeJpegToBytes(candidate, 25));
                return;
            }
        }
    }

    private static byte[] EncodeJpegToBytes(BitmapSource bmp, int quality)
    {
        var enc = new JpegBitmapEncoder { QualityLevel = quality };
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        if (Owner != null) DialogResult = false;
        Close();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !_isRunning)
        {
            if (Owner != null) DialogResult = false;
            Close();
        }
    }
}
