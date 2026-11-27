using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace SiamCore;

public enum SiamDialogMood
{
    Delete,
    Info,
    Warning
}

public static class SiamDialog
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);

    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    /// <summary>Moves a file or folder safely to the Windows Recycle Bin.</summary>
    public static bool SendToRecycleBin(string path)
    {
        var op = new SHFILEOPSTRUCT
        {
            wFunc = FO_DELETE,
            pFrom = path + "\0\0",
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI
        };
        return SHFileOperation(ref op) == 0 && !op.fAnyOperationsAborted;
    }

    public static bool ConfirmDelete(Window? owner, string targetSummary, bool permanent, string? subNote = null)
    {
        return ShowCustom(
            owner,
            title: permanent ? "영구 삭제 확인" : "휴지통 이동",
            headline: permanent ? "정말 영구 삭제할까요?" : "휴지통으로 보낼까요?",
            body: targetSummary,
            subNote: subNote ?? (permanent
                ? "⚠️ 휴지통을 거치지 않고 즉시 영구 삭제되며 복구할 수 없습니다!"
                : "💡 Windows 휴지통으로 이동되어 언제든 복구할 수 있어요. (영구 삭제: Alt+Del)"),
            mood: SiamDialogMood.Delete,
            confirmText: permanent ? "🔥 영구 삭제" : "🗑️ 휴지통으로",
            cancelText: "취소",
            isDanger: permanent);
    }

    public static void ShowInfo(Window? owner, string title, string message, SiamDialogMood mood = SiamDialogMood.Info)
    {
        ShowCustom(
            owner,
            title: title,
            headline: title,
            body: message,
            subNote: null,
            mood: mood,
            confirmText: "확인",
            cancelText: null,
            isDanger: false);
    }

    public static bool ShowUpdateAvailable(Window? owner, UpdateCheckResult info)
    {
        string notes = string.IsNullOrWhiteSpace(info.ReleaseNotes)
            ? "새로운 기능과 개선 사항이 포함되어 있어요!"
            : (info.ReleaseNotes.Length > 260 ? info.ReleaseNotes[..260] + "..." : info.ReleaseNotes);

        return ShowCustom(
            owner,
            title: "새 업데이트 알림",
            headline: $"샴씨 v{info.LatestVersion} 업데이트가 있어요! 🎉",
            body: $"현재 버전: v{info.CurrentVersion}  →  최신 버전: v{info.LatestVersion}\n\n{notes}",
            subNote: "💡 [바로 업데이트]를 누르면 자동으로 새 버전을 받아 적용 후 재시작해요!",
            mood: SiamDialogMood.Info,
            confirmText: "⬇️ 바로 업데이트",
            cancelText: "나중에",
            isDanger: false);
    }

    public static async Task<bool> RunUpdateWithProgressDialogAsync(Window? owner, UpdateCheckResult info)
    {
        var win = CreateShellWindow(owner, 450);
        using var cts = new CancellationTokenSource();

        var layout = new DockPanel();
        layout.Children.Add(CreateHeaderBar(win, $"업데이트 중 (v{info.LatestVersion})", "siamsee_icon.png"));

        var grid = new Grid { Margin = new Thickness(20, 16, 20, 18) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var sprite = CreateSprite("siam_cheer.png", 86);
        Grid.SetColumn(sprite, 0);
        grid.Children.Add(sprite);

        var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        right.Children.Add(new TextBlock
        {
            Text = $"샴씨 v{info.LatestVersion} 업데이트 중... 🐾",
            FontSize = 14.5,
            FontWeight = FontWeights.Bold,
            Foreground = GetBrush("TextPrimaryBrush"),
            Margin = new Thickness(0, 0, 0, 8)
        });

        var txtStatus = new TextBlock
        {
            Text = "다운로드 준비 중...",
            FontSize = 12,
            Foreground = GetBrush("TextSecondaryBrush"),
            Margin = new Thickness(0, 0, 0, 8)
        };
        right.Children.Add(txtStatus);

        var progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Height = 12,
            Foreground = GetBrush("AccentChocoBrush"),
            Background = GetBrush("BgSecondaryBrush"),
            BorderBrush = GetBrush("BorderSubtleBrush"),
            Margin = new Thickness(0, 0, 0, 14)
        };
        right.Children.Add(progressBar);

        var btnCancel = CreatePillButton("취소", isPrimary: false, isDanger: false);
        btnCancel.HorizontalAlignment = HorizontalAlignment.Right;
        btnCancel.Click += (_, _) => { try { cts.Cancel(); } catch { } };
        right.Children.Add(btnCancel);

        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        layout.Children.Add(grid);
        SetShellContent(win, layout);

        var progress = new Progress<(double Percent, string StatusText)>(p =>
        {
            progressBar.Value = p.Percent;
            txtStatus.Text = p.StatusText;
        });

        win.Show();
        var (ok, err) = await UpdateChecker.DownloadAndApplySelfUpdateAsync(info, progress, cts.Token);
        win.Close();

        if (ok)
        {
            Application.Current.Shutdown();
            return true;
        }

        if (!string.IsNullOrEmpty(err) && !cts.IsCancellationRequested)
            ShowInfo(owner, "업데이트 오류", err, SiamDialogMood.Warning);
        return false;
    }

    public static string? ShowInputBox(Window? owner, string title, string prompt, string initialValue, string okText = "저장")
    {
        var win = CreateShellWindow(owner, 450);
        string? resultText = null;

        var layout = new DockPanel();
        layout.Children.Add(CreateHeaderBar(win, title, "siamsee_icon.png"));

        var bodyGrid = new Grid { Margin = new Thickness(20, 14, 20, 18) };
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var sprite = CreateSprite("siam_wave.png", 76);
        Grid.SetColumn(sprite, 0);
        bodyGrid.Children.Add(sprite);

        var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        right.Children.Add(new TextBlock
        {
            Text = prompt,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = GetBrush("TextPrimaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        });

        var tbBorder = new Border
        {
            Background = GetBrush("BgCardBrush"),
            BorderBrush = GetBrush("AccentChocoBrush"),
            BorderThickness = new Thickness(1.4),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 0, 0, 14)
        };
        var tb = new TextBox
        {
            Text = initialValue,
            FontSize = 13,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = GetBrush("TextPrimaryBrush"),
            CaretBrush = GetBrush("TextPrimaryBrush")
        };
        tbBorder.Child = tb;
        right.Children.Add(tbBorder);

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var btnCancel = CreatePillButton("취소", isPrimary: false, isDanger: false);
        btnCancel.IsCancel = true;
        btnCancel.Margin = new Thickness(0, 0, 8, 0);

        var btnOk = CreatePillButton(okText, isPrimary: true, isDanger: false);
        btnOk.IsDefault = true;
        btnOk.Click += (_, _) => { resultText = tb.Text; win.DialogResult = true; win.Close(); };

        btnRow.Children.Add(btnCancel);
        btnRow.Children.Add(btnOk);
        right.Children.Add(btnRow);

        Grid.SetColumn(right, 1);
        bodyGrid.Children.Add(right);
        layout.Children.Add(bodyGrid);

        SetShellContent(win, layout);
        win.Loaded += (_, _) => { tb.Focus(); tb.SelectAll(); };

        return win.ShowDialog() == true ? resultText : null;
    }

    public static string? ShowRename(Window? owner, string currentName)
    {
        var win = CreateShellWindow(owner, 430);
        string? resultText = null;

        var layout = new DockPanel();
        layout.Children.Add(CreateHeaderBar(win, "이름 변경", "siamsee_icon.png"));

        var bodyGrid = new Grid { Margin = new Thickness(20, 14, 20, 18) };
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var sprite = CreateSprite("siam_happy.png", 76);
        Grid.SetColumn(sprite, 0);
        bodyGrid.Children.Add(sprite);

        var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        right.Children.Add(new TextBlock
        {
            Text = "새로운 이름을 입력해주세요",
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            Foreground = GetBrush("TextPrimaryBrush"),
            Margin = new Thickness(0, 0, 0, 8)
        });

        var tbBorder = new Border
        {
            Background = GetBrush("BgCardBrush"),
            BorderBrush = GetBrush("AccentChocoBrush"),
            BorderThickness = new Thickness(1.4),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 0, 0, 14)
        };
        var tb = new TextBox
        {
            Text = currentName,
            FontSize = 13,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = GetBrush("TextPrimaryBrush"),
            CaretBrush = GetBrush("TextPrimaryBrush")
        };
        tbBorder.Child = tb;
        right.Children.Add(tbBorder);

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var btnCancel = CreatePillButton("취소", isPrimary: false, isDanger: false);
        btnCancel.IsCancel = true;
        btnCancel.Margin = new Thickness(0, 0, 8, 0);

        var btnOk = CreatePillButton("✏️ 변경하기", isPrimary: true, isDanger: false);
        btnOk.IsDefault = true;
        btnOk.Click += (_, _) => { resultText = tb.Text; win.DialogResult = true; win.Close(); };

        btnRow.Children.Add(btnCancel);
        btnRow.Children.Add(btnOk);
        right.Children.Add(btnRow);

        Grid.SetColumn(right, 1);
        bodyGrid.Children.Add(right);
        layout.Children.Add(bodyGrid);

        SetShellContent(win, layout);
        win.Loaded += (_, _) =>
        {
            tb.Focus();
            int dot = currentName.LastIndexOf('.');
            tb.Select(0, dot > 0 ? dot : currentName.Length);
        };

        return win.ShowDialog() == true ? resultText : null;
    }

    private static bool ShowCustom(
        Window? owner,
        string title,
        string headline,
        string body,
        string? subNote,
        SiamDialogMood mood,
        string confirmText,
        string? cancelText,
        bool isDanger)
    {
        var win = CreateShellWindow(owner, 430);

        var layout = new DockPanel();
        layout.Children.Add(CreateHeaderBar(win, title, "siamsee_icon.png"));

        var contentGrid = new Grid { Margin = new Thickness(20, 14, 20, 18) };
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(102) });
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        string spriteName = mood switch
        {
            SiamDialogMood.Delete => "siam_surprised.png",
            SiamDialogMood.Warning => "siam_surprised.png",
            _ => "siam_happy.png"
        };
        var sprite = CreateSprite(spriteName, 92);
        Grid.SetColumn(sprite, 0);
        contentGrid.Children.Add(sprite);

        var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        right.Children.Add(new TextBlock
        {
            Text = headline,
            FontSize = 15.5,
            FontWeight = FontWeights.Bold,
            Foreground = GetBrush("TextPrimaryBrush"),
            Margin = new Thickness(0, 0, 0, 8)
        });

        var msgCard = new Border
        {
            Background = GetBrush("BgCardBrush"),
            BorderBrush = GetBrush("BorderSubtleBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(11, 8, 11, 8),
            Margin = new Thickness(0, 0, 0, string.IsNullOrEmpty(subNote) ? 14 : 6)
        };
        msgCard.Child = new TextBlock
        {
            Text = body,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = GetBrush("TextPrimaryBrush"),
            TextWrapping = TextWrapping.Wrap
        };
        right.Children.Add(msgCard);

        if (!string.IsNullOrEmpty(subNote))
        {
            right.Children.Add(new TextBlock
            {
                Text = subNote,
                FontSize = 11,
                Foreground = GetBrush("TextSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 0, 0, 14)
            });
        }

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        if (cancelText != null)
        {
            var btnCancel = CreatePillButton(cancelText, isPrimary: false, isDanger: false);
            btnCancel.IsCancel = true;
            btnCancel.Margin = new Thickness(0, 0, 8, 0);
            btnRow.Children.Add(btnCancel);
        }

        var btnConfirm = CreatePillButton(confirmText, isPrimary: true, isDanger: isDanger);
        btnConfirm.IsDefault = true;
        btnConfirm.Click += (_, _) => { win.DialogResult = true; win.Close(); };
        btnRow.Children.Add(btnConfirm);

        right.Children.Add(btnRow);

        Grid.SetColumn(right, 1);
        contentGrid.Children.Add(right);
        layout.Children.Add(contentGrid);

        SetShellContent(win, layout);
        return win.ShowDialog() == true;
    }

    private static Window CreateShellWindow(Window? owner, double width)
    {
        var win = new Window
        {
            Width = width,
            SizeToContent = SizeToContent.Height,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            FontFamily = new FontFamily("Malgun Gothic, Segoe UI"),
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen
        };
        if (owner != null && owner.IsLoaded) win.Owner = owner;
        win.KeyDown += (_, e) => { if (e.Key == Key.Escape) { win.DialogResult = false; win.Close(); } };
        return win;
    }

    private static void SetShellContent(Window win, UIElement content)
    {
        var outer = new Border
        {
            Margin = new Thickness(14),
            CornerRadius = new CornerRadius(16),
            Background = GetBrush("BgPrimaryBrush"),
            BorderBrush = GetBrush("BorderSubtleBrush"),
            BorderThickness = new Thickness(1.4),
            Effect = new DropShadowEffect
            {
                BlurRadius = 18,
                ShadowDepth = 4,
                Opacity = 0.28,
                Color = Colors.Black
            },
            Child = content
        };
        win.Content = outer;
    }

    private static Border CreateHeaderBar(Window win, string title, string iconAsset)
    {
        var header = new Border
        {
            Background = GetBrush("BgSecondaryBrush"),
            BorderBrush = GetBrush("BorderSubtleBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(15, 15, 0, 0),
            Padding = new Thickness(14, 9, 10, 9)
        };
        header.MouseLeftButtonDown += (_, e) => { if (e.LeftButton == MouseButtonState.Pressed) win.DragMove(); };

        var dp = new DockPanel();
        var closeBtn = new Button
        {
            Content = "✕",
            Width = 26,
            Height = 26,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = GetBrush("TextSecondaryBrush"),
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            Cursor = Cursors.Hand
        };
        closeBtn.Click += (_, _) => { win.DialogResult = false; win.Close(); };
        DockPanel.SetDock(closeBtn, Dock.Right);
        dp.Children.Add(closeBtn);

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(CreateSprite(iconAsset, 22));
        left.Children.Add(new TextBlock
        {
            Text = $"샴씨 · {title}",
            FontSize = 12.5,
            FontWeight = FontWeights.Bold,
            Foreground = GetBrush("TextPrimaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(7, 0, 0, 0)
        });
        dp.Children.Add(left);

        header.Child = dp;
        DockPanel.SetDock(header, Dock.Top);
        return header;
    }

    private static Image CreateSprite(string fileName, double size)
    {
        var img = new Image
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        try
        {
            img.Source = new BitmapImage(new Uri($"pack://application:,,,/SiamCore;component/Assets/{fileName}"));
        }
        catch { }
        return img;
    }

    private static Button CreatePillButton(string text, bool isPrimary, bool isDanger)
    {
        var btn = new Button
        {
            Content = text,
            MinWidth = 82,
            Padding = new Thickness(14, 7, 14, 7),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Cursor = Cursors.Hand,
            Style = (Style)Application.Current.Resources[isPrimary ? "SiamPrimaryButtonStyle" : "SiamButtonStyle"]
        };
        if (isDanger)
        {
            var coral = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D9534F"));
            coral.Freeze();
            btn.Background = coral;
            btn.BorderBrush = coral;
            btn.Foreground = Brushes.White;
        }
        return btn;
    }

    private static Brush GetBrush(string key) =>
        Application.Current.Resources[key] as Brush ?? Brushes.Gray;
}
