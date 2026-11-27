using System.Collections.ObjectModel;
using System.Diagnostics;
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

public partial class BatchEditWindow : Window
{
    public sealed record RenamePreviewRow(string OriginalName, string TargetName);
    public sealed record BatchLogRow(string OriginalName, string SavedName, string Status);

    private readonly List<ExplorerItem> _targets;
    private readonly List<int> _activeSteps = new();
    private int _stepCursor; // index inside _activeSteps (0=select, 1=resize, 2=rotate, 3=rename, 4=format, 5=run)
    private bool _isRunning;
    private string? _lastOutputFolder;

    // Rotation state
    private int _rotAngle; // 0, 90, 180, 270
    private bool _flipH;
    private bool _flipV;
    private BitmapSource? _samplePreviewBmp;

    private readonly ObservableCollection<BatchLogRow> _logRows = new();
    public int ProcessedCount { get; private set; }

    public BatchEditWindow(Window? owner, List<ExplorerItem> targets)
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
        ResultLogList.ItemsSource = _logRows;

        if (_targets.Count > 0)
            TxtBCustomDir.Text = Path.GetDirectoryName(_targets[0].FullPath) ?? "";

        Loaded += async (_, _) =>
        {
            UpdateFileSummary();
            RebuildActiveSteps();
            ShowCurrentStep();
            await LoadSamplePreviewAsync();
        };
    }

    private void UpdateFileSummary()
    {
        TxtFileSummary.Text = $"선택된 이미지: {_targets.Count}개";
    }

    private async Task LoadSamplePreviewAsync()
    {
        if (_targets.Count == 0) return;
        try
        {
            _samplePreviewBmp = await ThumbnailService.LoadFullImageAsync(_targets[0].FullPath, CancellationToken.None);
            ImgRotBefore.Source = _samplePreviewBmp;
            UpdateRotatePreview();
        }
        catch { }
    }

    private void RebuildActiveSteps()
    {
        _activeSteps.Clear();
        _activeSteps.Add(0); // Feature select
        if (ChkEnableResize.IsChecked == true) _activeSteps.Add(1);
        if (ChkEnableRotate.IsChecked == true) _activeSteps.Add(2);
        if (ChkEnableRename.IsChecked == true) _activeSteps.Add(3);
        if (ChkEnableFormat.IsChecked == true || _activeSteps.Count == 1) _activeSteps.Add(4);
        _activeSteps.Add(5); // Run & results
    }

    private void ShowCurrentStep()
    {
        int stepId = _activeSteps[_stepCursor];
        Step0Panel.Visibility = stepId == 0 ? Visibility.Visible : Visibility.Collapsed;
        Step1Panel.Visibility = stepId == 1 ? Visibility.Visible : Visibility.Collapsed;
        Step2Panel.Visibility = stepId == 2 ? Visibility.Visible : Visibility.Collapsed;
        Step3Panel.Visibility = stepId == 3 ? Visibility.Visible : Visibility.Collapsed;
        Step4Panel.Visibility = stepId == 4 ? Visibility.Visible : Visibility.Collapsed;
        Step5Panel.Visibility = stepId == 5 ? Visibility.Visible : Visibility.Collapsed;

        (string badge, string mascot, string speech) = stepId switch
        {
            0 => ("1단계 · 기능 선택", "siam_wave.png", "여러 장의 이미지를 한 번에 뚝딱! 원하는 편집 기능을 골라주세요 🐾"),
            1 => ("크기 변경 설정", "siam_happy.png", "비율, 해상도, 특정 축, 목표 용량(KB) 중 편한 방식을 골라주세요!"),
            2 => ("회전 / 반전 설정", "siam_happy.png", "미리보기를 보면서 회전이나 좌우·상하 반전을 설정해보세요 ↻"),
            3 => ("이름 일괄 변경", "siam_happy.png", "[%N]은 자동 연번, [%O]는 원본 이름이에요! 아래 표에서 바로 확인돼요."),
            4 => ("포맷 · 저장 경로", "siam_cheer.png", "마지막 단계예요! 저장할 포맷과 폴더를 정하고 실행해보세요 ✨"),
            _ => ("작업 진행 / 완료", "siam_cheer.png", "샴냐가 열심히 이미지를 변환하고 있어요! 잠시만 기다려주세요 🐾")
        };

        TxtStepBadge.Text = badge;
        TxtMascotSpeech.Text = speech;
        try { ImgMascot.Source = new BitmapImage(new Uri($"pack://application:,,,/SiamCore;component/Assets/{mascot}")); } catch { }

        BtnPrev.IsEnabled = _stepCursor > 0 && stepId != 5 && !_isRunning;
        BtnAddMoreFiles.IsEnabled = stepId == 0 && !_isRunning;

        if (stepId == 5)
        {
            BtnNext.Content = "완료";
            BtnNext.IsEnabled = !_isRunning;
            BtnCancel.IsEnabled = !_isRunning;
        }
        else if (_stepCursor == _activeSteps.Count - 2)
        {
            BtnNext.Content = "✨ 일괄편집 실행";
            BtnNext.IsEnabled = true;
        }
        else
        {
            BtnNext.Content = "다음 ▶";
            BtnNext.IsEnabled = true;
        }

        if (stepId == 3) RefreshRenamePreview();
        RebuildStepIndicator(stepId);
    }

    private void RebuildStepIndicator(int currentStepId)
    {
        StepIndicatorPanel.Children.Clear();
        foreach (int id in _activeSteps)
        {
            string label = id switch
            {
                0 => "1. 기능 선택",
                1 => "• 크기 변경",
                2 => "• 회전 / 반전",
                3 => "• 이름 변경",
                4 => "• 포맷 · 저장",
                _ => "• 완료 결과"
            };
            bool active = id == currentStepId;
            StepIndicatorPanel.Children.Add(new TextBlock
            {
                Text = active ? $"▶ {label}" : $"   {label}",
                FontSize = 12,
                FontWeight = active ? FontWeights.Bold : FontWeights.Normal,
                Foreground = active
                    ? (Brush)Application.Current.Resources["AccentChocoBrush"]
                    : (Brush)Application.Current.Resources["TextSecondaryBrush"],
                Margin = new Thickness(0, 3, 0, 3)
            });
        }
    }

    private void BtnPrev_Click(object sender, RoutedEventArgs e)
    {
        if (_stepCursor > 0 && !_isRunning)
        {
            _stepCursor--;
            ShowCurrentStep();
        }
    }

    private async void BtnNext_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        int currentId = _activeSteps[_stepCursor];

        if (currentId == 0)
        {
            if (_targets.Count == 0)
            {
                SiamDialog.ShowInfo(this, "알림", "편집할 이미지를 먼저 추가해주세요.", SiamDialogMood.Warning);
                return;
            }
            RebuildActiveSteps();
        }

        if (currentId == 5)
        {
            if (Owner != null) DialogResult = ProcessedCount > 0;
            Close();
            return;
        }

        _stepCursor++;
        ShowCurrentStep();

        if (_activeSteps[_stepCursor] == 5)
            await ExecuteBatchAsync();
    }

    private void BtnAddMoreFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "일괄편집할 이미지 추가",
            Multiselect = true,
            Filter = "이미지 파일|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif;*.tif;*.tiff;*.psd;*.psb;*.clip;*.lip|모든 파일|*.*"
        };
        if (dlg.ShowDialog() != true) return;
        var seen = new HashSet<string>(_targets.Select(t => t.FullPath), StringComparer.OrdinalIgnoreCase);
        foreach (string f in dlg.FileNames)
        {
            if (seen.Add(f))
            {
                var item = ImageToolsHelper.CreateExplorerItemFromFile(f);
                if (item != null && item.IsImage) _targets.Add(item);
            }
        }
        UpdateFileSummary();
        if (_samplePreviewBmp == null) _ = LoadSamplePreviewAsync();
    }

    // --- Rotate Preview ---
    private void BtnRot90_Click(object sender, RoutedEventArgs e) { _rotAngle = (_rotAngle + 90) % 360; UpdateRotatePreview(); }
    private void BtnRotM90_Click(object sender, RoutedEventArgs e) { _rotAngle = (_rotAngle + 270) % 360; UpdateRotatePreview(); }
    private void BtnRot180_Click(object sender, RoutedEventArgs e) { _rotAngle = (_rotAngle + 180) % 360; UpdateRotatePreview(); }
    private void BtnFlipH_Click(object sender, RoutedEventArgs e) { _flipH = !_flipH; UpdateRotatePreview(); }
    private void BtnFlipV_Click(object sender, RoutedEventArgs e) { _flipV = !_flipV; UpdateRotatePreview(); }
    private void BtnRotReset_Click(object sender, RoutedEventArgs e) { _rotAngle = 0; _flipH = false; _flipV = false; UpdateRotatePreview(); }

    private void UpdateRotatePreview()
    {
        var desc = new List<string>();
        if (_rotAngle != 0) desc.Add($"{_rotAngle}° 회전");
        if (_flipH) desc.Add("좌우반전");
        if (_flipV) desc.Add("상하반전");
        TxtRotAfterLabel.Text = desc.Count == 0 ? "적용 후 (변경 없음)" : $"적용 후 ({string.Join(" + ", desc)})";

        if (_samplePreviewBmp == null) return;
        ImgRotAfter.Source = ApplyRotationTransform(_samplePreviewBmp, _rotAngle, _flipH, _flipV);
    }

    private static BitmapSource ApplyRotationTransform(BitmapSource src, int angle, bool flipH, bool flipV)
    {
        if (angle == 0 && !flipH && !flipV) return src;
        BitmapSource work = src;
        if (angle != 0)
        {
            var r = new TransformedBitmap(work, new RotateTransform(angle));
            r.Freeze();
            work = r;
        }
        if (flipH || flipV)
        {
            var f = new TransformedBitmap(work, new ScaleTransform(flipH ? -1 : 1, flipV ? -1 : 1));
            f.Freeze();
            work = f;
        }
        return work;
    }

    // --- Rename Preview ---
    private void RenameOption_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) RefreshRenamePreview();
    }

    private string ResolveTargetExt(ExplorerItem item)
    {
        if (ChkEnableResize.IsChecked == true && RbBKb.IsChecked == true) return ".jpg";
        if (ChkEnableFormat.IsChecked == true)
        {
            string tag = (CmbBFormat.SelectedItem as ComboBoxItem)?.Tag as string ?? "keep";
            if (tag != "keep") return tag;
        }
        string orig = item.Extension.ToLowerInvariant();
        return orig is ".jpg" or ".jpeg" or ".png" or ".bmp" or ".tif" or ".tiff" ? orig : ".png";
    }

    private string BuildRenamedStem(ExplorerItem item, int index)
    {
        string origStem = Path.GetFileNameWithoutExtension(item.FullPath);
        if (ChkEnableRename.IsChecked != true) return origStem;

        string pattern = string.IsNullOrWhiteSpace(TxtRenamePattern.Text) ? "[%O]" : TxtRenamePattern.Text;
        int startNum = int.TryParse(TxtStartNum.Text, out int sn) ? sn : 1;
        int digits = int.TryParse((CmbDigits.SelectedItem as ComboBoxItem)?.Tag as string, out int d) ? d : 2;
        string numStr = (startNum + index).ToString($"D{digits}");

        string result = pattern.Replace("[%N]", numStr).Replace("[%O]", origStem);

        if (!string.IsNullOrEmpty(TxtFindStr.Text))
            result = result.Replace(TxtFindStr.Text, TxtReplaceStr.Text ?? "");

        result = CmbCase.SelectedIndex switch
        {
            1 => result.ToLowerInvariant(),
            2 => result.ToUpperInvariant(),
            _ => result
        };

        foreach (char bad in Path.GetInvalidFileNameChars())
            result = result.Replace(bad, '_');
        return string.IsNullOrWhiteSpace(result) ? origStem : result;
    }

    private void RefreshRenamePreview()
    {
        if (RenamePreviewList == null) return;
        var rows = new List<RenamePreviewRow>();
        for (int i = 0; i < _targets.Count; i++)
        {
            var item = _targets[i];
            rows.Add(new RenamePreviewRow(item.DisplayName, BuildRenamedStem(item, i) + ResolveTargetExt(item)));
        }
        RenamePreviewList.ItemsSource = rows;
    }

    private void SliderBQuality_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtBQualityVal != null) TxtBQualityVal.Text = $"{(int)e.NewValue}%";
    }

    private void BPath_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        TxtBSubFolder.IsEnabled = RbBPathSub.IsChecked == true;
        bool custom = RbBPathCustom.IsChecked == true;
        TxtBCustomDir.IsEnabled = custom;
        BtnBBrowse.IsEnabled = custom;
    }

    private void BtnBBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "일괄편집 결과 저장 폴더 선택" };
        if (Directory.Exists(TxtBCustomDir.Text)) dlg.InitialDirectory = TxtBCustomDir.Text;
        if (dlg.ShowDialog() == true) TxtBCustomDir.Text = dlg.FolderName;
    }

    private async Task ExecuteBatchAsync()
    {
        _isRunning = true;
        BtnNext.IsEnabled = false;
        BtnPrev.IsEnabled = false;
        BtnCancel.IsEnabled = false;
        BtnOpenOutFolder.IsEnabled = false;
        _logRows.Clear();

        bool doResize = ChkEnableResize.IsChecked == true;
        bool doRotate = ChkEnableRotate.IsChecked == true;
        int resizeMode = RbBPercent.IsChecked == true ? 0 : RbBRes.IsChecked == true ? 1 : RbBAxis.IsChecked == true ? 2 : 3;
        double pct = double.TryParse(TxtBPct.Text, out double p) ? Math.Clamp(p, 5, 400) / 100.0 : 0.5;
        int reqW = int.TryParse(TxtBW.Text, out int w) ? Math.Clamp(w, 8, 16000) : 1280;
        int reqH = int.TryParse(TxtBH.Text, out int h) ? Math.Clamp(h, 8, 16000) : 720;
        bool keepAspect = ChkBKeepAspect.IsChecked == true;
        int axisMode = CmbBAxis.SelectedIndex;
        int axisPx = int.TryParse(TxtBAxisPx.Text, out int ap) ? Math.Clamp(ap, 8, 16000) : 1280;
        long targetBytes = (int.TryParse(TxtBKb.Text, out int kb) ? Math.Clamp(kb, 10, 50000) : 500) * 1024L;

        int jpgQuality = (int)SliderBQuality.Value;
        bool pathSub = RbBPathSub.IsChecked == true;
        bool pathCustom = RbBPathCustom.IsChecked == true;
        string subName = string.IsNullOrWhiteSpace(TxtBSubFolder.Text) ? "일괄편집" : TxtBSubFolder.Text.Trim();
        string customDir = TxtBCustomDir.Text.Trim();
        int dupMode = CmbBDup.SelectedIndex;
        bool deleteOrig = ChkBDeleteOrig.IsChecked == true;

        int done = 0;
        for (int i = 0; i < _targets.Count; i++)
        {
            var item = _targets[i];
            TxtResultHeader.Text = $"✨ 일괄편집 중 ({i + 1} / {_targets.Count}): {item.DisplayName}";
            BatchProgress.Value = (double)i / _targets.Count * 100.0;

            string srcDir = Path.GetDirectoryName(item.FullPath)!;
            string outDir = pathCustom && !string.IsNullOrEmpty(customDir)
                ? customDir
                : pathSub ? Path.Combine(srcDir, subName) : srcDir;
            _lastOutputFolder = outDir;

            try
            {
                Directory.CreateDirectory(outDir);
                string ext = ResolveTargetExt(item);
                string stem = BuildRenamedStem(item, i);
                string outPath = Path.Combine(outDir, stem + ext);

                if (File.Exists(outPath))
                {
                    if (dupMode == 2)
                    {
                        _logRows.Add(new BatchLogRow(item.DisplayName, Path.GetFileName(outPath), "건너뜀 (중복)"));
                        continue;
                    }
                    if (dupMode == 0)
                    {
                        int n = 1;
                        while (File.Exists(outPath))
                            outPath = Path.Combine(outDir, $"{stem} ({n++}){ext}");
                    }
                }

                var bmp = await ThumbnailService.LoadFullImageAsync(item.FullPath, CancellationToken.None);
                if (bmp == null)
                {
                    _logRows.Add(new BatchLogRow(item.DisplayName, "-", "로드 실패"));
                    continue;
                }

                await Task.Run(() =>
                {
                    BitmapSource work = bmp;
                    if (doRotate)
                        work = ApplyRotationTransform(work, _rotAngle, _flipH, _flipV);

                    if (doResize && resizeMode != 3 && work.PixelWidth > 0 && work.PixelHeight > 0)
                    {
                        double sx, sy;
                        if (resizeMode == 0) sx = sy = pct;
                        else if (resizeMode == 1)
                        {
                            if (keepAspect) { double s = Math.Min((double)reqW / work.PixelWidth, (double)reqH / work.PixelHeight); sx = sy = s; }
                            else { sx = (double)reqW / work.PixelWidth; sy = (double)reqH / work.PixelHeight; }
                        }
                        else
                        {
                            double s = axisMode switch
                            {
                                0 => (double)axisPx / Math.Max(work.PixelWidth, work.PixelHeight),
                                1 => (double)axisPx / Math.Min(work.PixelWidth, work.PixelHeight),
                                2 => (double)axisPx / work.PixelWidth,
                                _ => (double)axisPx / work.PixelHeight
                            };
                            sx = sy = s;
                        }

                        if (Math.Abs(sx - 1.0) > 0.002 || Math.Abs(sy - 1.0) > 0.002)
                        {
                            var tb = new TransformedBitmap(work, new ScaleTransform(sx, sy));
                            tb.Freeze();
                            work = tb;
                        }
                    }

                    if (doResize && resizeMode == 3)
                        SaveTargetBytesJpg(work, outPath, targetBytes);
                    else
                        ImageToolsHelper.SaveBitmapWithFormat(work, outPath, jpgQuality);
                });

                done++;
                _logRows.Add(new BatchLogRow(item.DisplayName, Path.GetFileName(outPath), "✅ 완료"));
                if (deleteOrig && !outPath.Equals(item.FullPath, StringComparison.OrdinalIgnoreCase))
                    SiamDialog.SendToRecycleBin(item.FullPath);
            }
            catch (Exception ex)
            {
                _logRows.Add(new BatchLogRow(item.DisplayName, "-", $"❌ {ex.Message}"));
            }
        }

        BatchProgress.Value = 100;
        ProcessedCount = done;
        TxtResultHeader.Text = $"🎉 일괄편집 완료! (성공 {done} / 전체 {_targets.Count}개)";
        TxtMascotSpeech.Text = $"짜잔! {done}개 이미지 편집이 모두 끝났어요! 폴더를 열어서 확인해보세요 🐾";
        _isRunning = false;
        BtnNext.IsEnabled = true;
        BtnCancel.IsEnabled = true;
        BtnOpenOutFolder.IsEnabled = !string.IsNullOrEmpty(_lastOutputFolder) && Directory.Exists(_lastOutputFolder);
    }

    private static void SaveTargetBytesJpg(BitmapSource src, string outPath, long maxBytes)
    {
        BitmapSource current = ImageToolsHelper.FlattenToBgr24(src);
        double scale = 1.0;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            BitmapSource cand = scale < 0.995 ? new TransformedBitmap(current, new ScaleTransform(scale, scale)) : current;
            int lo = 20, hi = 95, bestQ = -1;
            byte[]? bestBuf = null;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                var enc = new JpegBitmapEncoder { QualityLevel = mid };
                enc.Frames.Add(BitmapFrame.Create(cand));
                using var ms = new MemoryStream();
                enc.Save(ms);
                byte[] buf = ms.ToArray();
                if (buf.Length <= maxBytes) { bestQ = mid; bestBuf = buf; lo = mid + 1; }
                else hi = mid - 1;
            }
            if (bestBuf != null && (bestQ >= 35 || attempt == 7))
            {
                File.WriteAllBytes(outPath, bestBuf);
                return;
            }
            scale *= 0.78;
        }
    }

    private void BtnOpenOutFolder_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_lastOutputFolder) && Directory.Exists(_lastOutputFolder))
            Process.Start("explorer.exe", $"\"{_lastOutputFolder}\"");
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        if (Owner != null) DialogResult = ProcessedCount > 0;
        Close();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !_isRunning)
        {
            if (Owner != null) DialogResult = ProcessedCount > 0;
            Close();
        }
    }
}
