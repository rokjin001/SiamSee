using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using SiamCore;
using SiamSee.Models;

namespace SiamSee;

public static class ImageToolsHelper
{
    public static async Task<bool> CopyPixelsToClipboardAsync(ExplorerItem item)
    {
        if (!item.IsImage) return false;
        var bmp = item.IsZipEntry && item.ZipPath != null && item.ZipEntryName != null
            ? await Task.Run(() => ZipImageHelper.LoadFullImage(item.ZipPath, item.ZipEntryName))
            : await ThumbnailService.LoadFullImageAsync(item.FullPath, CancellationToken.None);
        if (bmp == null) return false;
        TranslateHelper.CopyImageReliable(bmp);
        return true;
    }

    public static ExplorerItem? CreateExplorerItemFromFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return ExplorerItem.FromFile(new FileInfo(path));
        }
        catch { return null; }
    }

    public static async Task<int> ShowRotateDialogAsync(Window? owner, List<ExplorerItem> items)
    {
        var targets = items.Where(x => x.IsImage && !x.IsZipEntry).ToList();
        if (targets.Count == 0) return 0;

        var dlg = CreateDialog(owner, $"회전하기 ({targets.Count}개 파일)", 370, 235);
        var root = new StackPanel { Margin = new Thickness(16) };

        root.Children.Add(new TextBlock
        {
            Text = "회전 방향을 선택하세요 (PSD·CLIP은 PNG 사본으로 안전 저장):",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        });

        var cmb = new ComboBox { SelectedIndex = 0, FontSize = 13, Margin = new Thickness(0, 0, 0, 12) };
        cmb.Items.Add("↻ 시계 방향 90°");
        cmb.Items.Add("↺ 반시계 방향 -90°");
        cmb.Items.Add("↕ 180° 회전");
        cmb.Items.Add("⇄ 좌우 반전");
        cmb.Items.Add("⇅ 상하 반전");
        root.Children.Add(cmb);

        var chkOverwrite = new CheckBox
        {
            Content = "원본 덮어쓰기 (PNG/JPG/BMP만, PSD·CLIP은 새 파일 저장)",
            IsChecked = false,
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 0, 14)
        };
        root.Children.Add(chkOverwrite);

        var btns = CreateOkCancel(dlg, "회전 실행");
        root.Children.Add(btns);
        dlg.Content = root;

        if (dlg.ShowDialog() != true) return 0;

        int mode = cmb.SelectedIndex;
        bool overwrite = chkOverwrite.IsChecked == true;
        int done = 0;

        foreach (var item in targets)
        {
            var bmp = await ThumbnailService.LoadFullImageAsync(item.FullPath, CancellationToken.None);
            if (bmp == null) continue;

            Transform transform = mode switch
            {
                0 => new RotateTransform(90),
                1 => new RotateTransform(-90),
                2 => new RotateTransform(180),
                3 => new ScaleTransform(-1, 1),
                _ => new ScaleTransform(1, -1)
            };
            var transformed = new TransformedBitmap(bmp, transform);
            transformed.Freeze();

            bool isNonDirect = item.IsPsd || item.IsClip || item.Extension.Equals(".webp", StringComparison.OrdinalIgnoreCase);
            string ext = isNonDirect ? ".png" : item.Extension;
            string outPath = (overwrite && !isNonDirect)
                ? item.FullPath
                : GetUniquePath(Path.GetDirectoryName(item.FullPath)!, Path.GetFileNameWithoutExtension(item.FullPath) + "_rot", ext);

            SaveBitmapWithFormat(transformed, outPath, 92);
            done++;
        }

        return done;
    }

    public static Task<int> ShowResizeDialogAsync(Window? owner, List<ExplorerItem> items)
    {
        var targets = items.Where(x => x.IsImage && !x.IsZipEntry).ToList();
        if (targets.Count == 0) return Task.FromResult(0);

        var win = new ImageResizeWindow(owner, targets);
        win.ShowDialog();
        return Task.FromResult(win.ResizedCount);
    }

    public static Task<int> ShowBatchEditDialogAsync(Window? owner, List<ExplorerItem> items)
    {
        var targets = items.Where(x => x.IsImage && !x.IsZipEntry).ToList();
        if (targets.Count == 0) return Task.FromResult(0);

        var win = new BatchEditWindow(owner, targets);
        win.ShowDialog();
        return Task.FromResult(win.ProcessedCount);
    }

    public static Task<int> ShowDecorateDialogAsync(Window? owner, List<ExplorerItem> items)
    {
        var targets = items.Where(x => x.IsImage && !x.IsZipEntry).ToList();
        if (targets.Count == 0) return Task.FromResult(0);

        var win = new SiamDecorateWindow(owner, targets);
        win.ShowDialog();
        return Task.FromResult(win.SavedCount);
    }

    public static Task<int> ShowConvertDialogAsync(Window? owner, List<ExplorerItem> items)
    {
        var targets = items.Where(x => x.IsImage && !x.IsZipEntry).ToList();
        if (targets.Count == 0) return Task.FromResult(0);

        var win = new FormatConvertWindow(owner, targets);
        win.ShowDialog();
        return Task.FromResult(win.ConvertedCount);
    }

    public static async Task PrintImageAsync(ExplorerItem item)
    {
        if (!item.IsImage) return;
        var bmp = await ThumbnailService.LoadFullImageAsync(item.FullPath, CancellationToken.None);
        if (bmp == null) return;

        var pd = new PrintDialog();
        if (pd.ShowDialog() != true) return;

        var img = new Image
        {
            Source = bmp,
            Stretch = Stretch.Uniform,
            Width = pd.PrintableAreaWidth - 40,
            Height = pd.PrintableAreaHeight - 40
        };
        img.Measure(new Size(pd.PrintableAreaWidth, pd.PrintableAreaHeight));
        img.Arrange(new Rect(20, 20, pd.PrintableAreaWidth - 40, pd.PrintableAreaHeight - 40));
        pd.PrintVisual(img, $"샴씨 인쇄 — {item.DisplayName}");
    }

    public static void ShowPropertiesDialog(Window owner, ExplorerItem item)
    {
        var win = new Window
        {
            Width = 470,
            SizeToContent = SizeToContent.Height,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            FontFamily = new FontFamily("Malgun Gothic, Segoe UI"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner
        };
        win.KeyDown += (_, e) => { if (e.Key == Key.Escape) win.Close(); };

        Brush bgPrimary = GetBrush("BgPrimaryBrush");
        Brush bgSecondary = GetBrush("BgSecondaryBrush");
        Brush bgCard = GetBrush("BgCardBrush");
        Brush borderBrush = GetBrush("BorderSubtleBrush");
        Brush textPrimary = GetBrush("TextPrimaryBrush");
        Brush textSecondary = GetBrush("TextSecondaryBrush");

        var layout = new DockPanel();

        // 1. Draggable Custom Header Bar
        var header = new Border
        {
            Background = bgSecondary,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(15, 15, 0, 0),
            Padding = new Thickness(14, 9, 10, 9)
        };
        header.MouseLeftButtonDown += (_, e) => { if (e.LeftButton == MouseButtonState.Pressed) win.DragMove(); };

        var headerDock = new DockPanel();
        var btnX = new Button
        {
            Content = "✕",
            Width = 26,
            Height = 26,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = textSecondary,
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            Cursor = Cursors.Hand
        };
        btnX.Click += (_, _) => win.Close();
        DockPanel.SetDock(btnX, Dock.Right);
        headerDock.Children.Add(btnX);

        var headerLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var appIcon = new Image { Width = 22, Height = 22, Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(appIcon, BitmapScalingMode.HighQuality);
        try { appIcon.Source = new BitmapImage(new Uri("pack://application:,,,/SiamCore;component/Assets/siamsee_icon.png")); } catch { }
        headerLeft.Children.Add(appIcon);
        headerLeft.Children.Add(new TextBlock
        {
            Text = "샴씨 · 파일 속성",
            FontSize = 12.5,
            FontWeight = FontWeights.Bold,
            Foreground = textPrimary,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(7, 0, 0, 0)
        });
        headerDock.Children.Add(headerLeft);
        header.Child = headerDock;
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);

        // 2. Main Body
        var body = new StackPanel { Margin = new Thickness(18, 16, 18, 18) };

        // Top Summary Card (Thumbnail + Filename + Format Badge)
        var summaryCard = new Border
        {
            Background = bgCard,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 0, 0, 12)
        };
        var sumGrid = new Grid();
        sumGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });
        sumGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var thumbBox = new Border
        {
            Width = 66,
            Height = 66,
            CornerRadius = new CornerRadius(10),
            Background = bgSecondary,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var previewImg = new Image { Stretch = Stretch.Uniform, Margin = new Thickness(4) };
        RenderOptions.SetBitmapScalingMode(previewImg, BitmapScalingMode.HighQuality);
        if (item.Thumbnail != null)
            previewImg.Source = item.Thumbnail;
        else
            try { previewImg.Source = new BitmapImage(new Uri("pack://application:,,,/SiamCore;component/Assets/siam_happy.png")); } catch { }
        thumbBox.Child = previewImg;
        Grid.SetColumn(thumbBox, 0);
        sumGrid.Children.Add(thumbBox);

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
        titleStack.Children.Add(new TextBlock
        {
            Text = item.DisplayName,
            FontSize = 14.5,
            FontWeight = FontWeights.Bold,
            Foreground = textPrimary,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6)
        });

        var badgeRow = new StackPanel { Orientation = Orientation.Horizontal };
        string badgeLabel = item.IsFolder ? "FOLDER" : item.IsZip ? "ZIP" : string.IsNullOrEmpty(item.BadgeText) ? "FILE" : item.BadgeText;
        var badgeBorder = new Border
        {
            Background = item.IsPsd
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D9534F"))
                : GetBrush("AccentChocoBrush"),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(0, 0, 6, 0)
        };
        badgeBorder.Child = new TextBlock { Text = badgeLabel, Foreground = Brushes.White, FontSize = 10.5, FontWeight = FontWeights.Bold };
        badgeRow.Children.Add(badgeBorder);

        if (!item.IsAnyFolder)
        {
            badgeRow.Children.Add(new TextBlock
            {
                Text = ExplorerItem.FormatSize(item.FileSize),
                FontSize = 11.5,
                Foreground = textSecondary,
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        titleStack.Children.Add(badgeRow);
        Grid.SetColumn(titleStack, 1);
        sumGrid.Children.Add(titleStack);
        summaryCard.Child = sumGrid;
        body.Children.Add(summaryCard);

        // Gather metadata
        string typeDesc = item.IsFolder ? "파일 폴더"
            : item.IsZip ? "ZIP 압축 파일"
            : item.IsOtherFile ? $"{item.BadgeText} 파일"
            : $"{item.BadgeText} 이미지";
        string resDesc = string.IsNullOrEmpty(item.DimensionsText) ? "-" : item.DimensionsText;
        string createdDesc = "-";
        string modifiedDesc = item.LastWriteTime > DateTime.MinValue ? item.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss") : "-";

        if (item.IsPsd && !item.IsZipEntry)
        {
            var meta = PsdFastReader.ReadMetadata(item.FullPath);
            if (meta != null)
            {
                typeDesc = $"{(meta.IsPsb ? "PSB" : "PSD")} 포토샵 문서 ({meta.ColorModeName} · {meta.Depth}bit · {meta.Channels}채널)";
                resDesc = $"{meta.Width:N0} × {meta.Height:N0} px";
            }
        }
        try
        {
            if (!item.IsZipEntry && File.Exists(item.FullPath))
                createdDesc = File.GetCreationTime(item.FullPath).ToString("yyyy-MM-dd HH:mm:ss");
            else if (item.IsFolder && Directory.Exists(item.FullPath))
                createdDesc = Directory.GetCreationTime(item.FullPath).ToString("yyyy-MM-dd HH:mm:ss");
        }
        catch { }

        // 3. Key-Value Details Card
        var detailCard = new Border
        {
            Background = bgCard,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 0, 14)
        };
        var detailStack = new StackPanel();
        AddPropRow(detailStack, "유형", typeDesc, textSecondary, textPrimary, borderBrush, addDivider: true);
        if (item.IsImage)
            AddPropRow(detailStack, "해상도", resDesc, textSecondary, textPrimary, borderBrush, addDivider: true);
        if (!item.IsAnyFolder)
            AddPropRow(detailStack, "크기", $"{ExplorerItem.FormatSize(item.FileSize)} ({item.FileSize:N0} 바이트)", textSecondary, textPrimary, borderBrush, addDivider: true);
        AddPropRow(detailStack, "위치", item.IsZipEntry ? (item.ZipPath ?? item.FullPath) : item.FullPath, textSecondary, textPrimary, borderBrush, addDivider: true);
        AddPropRow(detailStack, "만든 날짜", createdDesc, textSecondary, textPrimary, borderBrush, addDivider: true);
        AddPropRow(detailStack, "수정한 날짜", modifiedDesc, textSecondary, textPrimary, borderBrush, addDivider: false);
        detailCard.Child = detailStack;
        body.Children.Add(detailCard);

        // 4. Bottom Action Buttons
        var btnDock = new DockPanel();
        var btnCopyPath = new Button
        {
            Content = "📋 경로 복사",
            Style = (Style)Application.Current.Resources["SiamButtonStyle"]
        };
        btnCopyPath.Click += (_, _) =>
        {
            Clipboard.SetText(item.IsZipEntry ? (item.ZipPath ?? item.FullPath) : item.FullPath);
            btnCopyPath.Content = "✅ 복사됨!";
        };
        DockPanel.SetDock(btnCopyPath, Dock.Left);
        btnDock.Children.Add(btnCopyPath);

        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        if (!item.IsZipEntry)
        {
            var btnExp = new Button
            {
                Content = "📂 탐색기에서 열기",
                Margin = new Thickness(0, 0, 8, 0),
                Style = (Style)Application.Current.Resources["SiamButtonStyle"]
            };
            btnExp.Click += (_, _) => Process.Start("explorer.exe", $"/select,\"{item.FullPath}\"");
            rightBtns.Children.Add(btnExp);
        }
        var btnClose = new Button
        {
            Content = "확인",
            Width = 78,
            IsDefault = true,
            IsCancel = true,
            Style = (Style)Application.Current.Resources["SiamPrimaryButtonStyle"]
        };
        btnClose.Click += (_, _) => win.Close();
        rightBtns.Children.Add(btnClose);
        btnDock.Children.Add(rightBtns);
        body.Children.Add(btnDock);

        layout.Children.Add(body);

        win.Content = new Border
        {
            Margin = new Thickness(14),
            CornerRadius = new CornerRadius(16),
            Background = bgPrimary,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1.4),
            Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 4, Opacity = 0.28, Color = Colors.Black },
            Child = layout
        };

        win.ShowDialog();
    }

    private static void AddPropRow(StackPanel parent, string label, string value, Brush labelBrush, Brush valueBrush, Brush dividerBrush, bool addDivider)
    {
        var g = new Grid { Margin = new Thickness(0, 5, 0, 5) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var lbl = new TextBlock { Text = label, FontSize = 12, Foreground = labelBrush, VerticalAlignment = VerticalAlignment.Top };
        var val = new TextBox
        {
            Text = value,
            IsReadOnly = true,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = valueBrush,
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            TextWrapping = TextWrapping.Wrap,
            Padding = new Thickness(0)
        };
        Grid.SetColumn(lbl, 0);
        Grid.SetColumn(val, 1);
        g.Children.Add(lbl);
        g.Children.Add(val);
        parent.Children.Add(g);

        if (addDivider)
            parent.Children.Add(new Border { Height = 1, Background = dividerBrush, Opacity = 0.55, Margin = new Thickness(0, 2, 0, 2) });
    }

    private static Brush GetBrush(string key) =>
        Application.Current.Resources[key] as Brush ?? Brushes.Gray;

    /// <summary>
    /// Thread-safe, pure-CPU alpha flatten onto crisp white background (Bgr24).
    /// Safe to run on any background thread without WPF Visual / RenderTargetBitmap STA leaks!
    /// </summary>
    public static BitmapSource FlattenToBgr24(BitmapSource work)
    {
        int w = work.PixelWidth;
        int h = work.PixelHeight;
        if (w <= 0 || h <= 0) return work;

        var bgra = work.Format == PixelFormats.Bgra32
            ? work
            : new FormatConvertedBitmap(work, PixelFormats.Bgra32, null, 0);

        int srcStride = w * 4;
        byte[] srcBuf = new byte[srcStride * h];
        bgra.CopyPixels(srcBuf, srcStride, 0);

        int dstStride = w * 3;
        byte[] dstBuf = new byte[dstStride * h];

        for (int y = 0; y < h; y++)
        {
            int sRow = y * srcStride;
            int dRow = y * dstStride;
            for (int x = 0; x < w; x++)
            {
                int si = sRow + x * 4;
                int di = dRow + x * 3;
                byte a = srcBuf[si + 3];
                if (a == 255)
                {
                    dstBuf[di] = srcBuf[si];
                    dstBuf[di + 1] = srcBuf[si + 1];
                    dstBuf[di + 2] = srcBuf[si + 2];
                }
                else if (a == 0)
                {
                    dstBuf[di] = 255;
                    dstBuf[di + 1] = 255;
                    dstBuf[di + 2] = 255;
                }
                else
                {
                    int inv = 255 - a;
                    dstBuf[di] = (byte)((srcBuf[si] * a + 255 * inv) / 255);
                    dstBuf[di + 1] = (byte)((srcBuf[si + 1] * a + 255 * inv) / 255);
                    dstBuf[di + 2] = (byte)((srcBuf[si + 2] * a + 255 * inv) / 255);
                }
            }
        }

        var result = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr24, null, dstBuf, dstStride);
        result.Freeze();
        return result;
    }

    public static void SaveBitmapWithFormat(BitmapSource bmp, string path, int jpgQuality)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        BitmapSource toSave = ext is ".jpg" or ".jpeg" or ".bmp" ? FlattenToBgr24(bmp) : bmp;
        BitmapEncoder enc = ext switch
        {
            ".jpg" or ".jpeg" => new JpegBitmapEncoder { QualityLevel = jpgQuality },
            ".bmp" => new BmpBitmapEncoder(),
            ".tif" or ".tiff" => new TiffBitmapEncoder(),
            ".gif" => new GifBitmapEncoder(),
            _ => new PngBitmapEncoder()
        };
        enc.Frames.Add(BitmapFrame.Create(toSave));
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        enc.Save(fs);
    }

    private static string GetUniquePath(string dir, string stem, string ext)
    {
        string p = Path.Combine(dir, stem + ext);
        int i = 1;
        while (File.Exists(p)) p = Path.Combine(dir, $"{stem} ({i++}){ext}");
        return p;
    }

    private static Window CreateDialog(Window? owner, string title, double width, double height) =>
        new()
        {
            Title = title,
            Width = width,
            Height = height,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Owner = owner,
            ShowInTaskbar = owner == null,
            ResizeMode = ResizeMode.NoResize,
            Background = (Brush)Application.Current.Resources["BgPrimaryBrush"],
            Foreground = (Brush)Application.Current.Resources["TextPrimaryBrush"],
            FontFamily = new FontFamily("Malgun Gothic, Segoe UI")
        };

    private static StackPanel CreateOkCancel(Window dlg, string okText)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = okText, Margin = new Thickness(0, 0, 8, 0), IsDefault = true, Style = (Style)Application.Current.Resources["SiamPrimaryButtonStyle"] };
        var cancel = new Button { Content = "취소", Width = 72, IsCancel = true, Style = (Style)Application.Current.Resources["SiamButtonStyle"] };
        ok.Click += (_, _) => { dlg.DialogResult = true; dlg.Close(); };
        row.Children.Add(ok);
        row.Children.Add(cancel);
        return row;
    }
}
