using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using SiamCore;
using SiamSee.Models;

namespace SiamSee;

public partial class SiamDecorateWindow : Window
{
    public sealed class DecoratePhotoItem : INotifyPropertyChanged
    {
        public string FullPath { get; }
        public string DisplayName => Path.GetFileName(FullPath);
        public BitmapSource? OriginalBitmap { get; set; }
        public BitmapSource? CurrentBitmap { get; set; }
        public Stack<BitmapSource> UndoStack { get; } = new();
        public Stack<BitmapSource> RedoStack { get; } = new();

        private BitmapSource? _thumb;
        public BitmapSource? Thumb { get => _thumb; set { _thumb = value; OnPropertyChanged(); } }

        private bool _isModified;
        public bool IsModified
        {
            get => _isModified;
            set { _isModified = value; OnPropertyChanged(); OnPropertyChanged(nameof(ModifiedVis)); }
        }
        public Visibility ModifiedVis => IsModified ? Visibility.Visible : Visibility.Collapsed;

        public DecoratePhotoItem(string path) => FullPath = path;

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? n = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    private readonly ObservableCollection<DecoratePhotoItem> _photos = new();
    private DecoratePhotoItem? _current;
    private BitmapSource? _pendingPreview;
    private string _selectedFilter = "none";
    private bool _isFitMode = true;
    private bool _suppressResizeSync;

    // Crop drag state (in image pixel coordinates)
    private bool _isDraggingCrop;
    private Point _cropStartDisp;
    private Rect _cropPixelRect;
    private bool _hasCropRect;

    public int SavedCount { get; private set; }

    public SiamDecorateWindow(Window? owner, List<ExplorerItem> targets)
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

        FilmstripList.ItemsSource = _photos;
        foreach (var item in targets.Where(x => x.IsImage && !x.IsZipEntry))
            _photos.Add(new DecoratePhotoItem(item.FullPath));

        Loaded += async (_, _) =>
        {
            UpdateStripTitle();
            await LoadAllThumbsAsync();
            if (_photos.Count > 0)
                FilmstripList.SelectedIndex = 0;
        };
    }

    private void UpdateStripTitle() => TxtStripTitle.Text = $"사진목록 ({_photos.Count}개)";

    private async Task LoadAllThumbsAsync()
    {
        foreach (var p in _photos.ToList())
        {
            if (p.Thumb != null) continue;
            try
            {
                var t = await ThumbnailService.LoadFullImageAsync(p.FullPath, CancellationToken.None);
                if (t != null)
                {
                    p.OriginalBitmap = t;
                    p.CurrentBitmap = t;
                    p.Thumb = MakeSmallThumb(t, 120);
                }
            }
            catch { }
        }
    }

    private static BitmapSource MakeSmallThumb(BitmapSource src, int maxEdge)
    {
        double s = Math.Min(1.0, (double)maxEdge / Math.Max(src.PixelWidth, src.PixelHeight));
        if (s >= 0.99) return src;
        var tb = new TransformedBitmap(src, new ScaleTransform(s, s));
        tb.Freeze();
        return tb;
    }

    private async void FilmstripList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _current = FilmstripList.SelectedItem as DecoratePhotoItem;
        if (_current == null)
        {
            ImgMainPreview.Source = null;
            TxtCurrentFileHeader.Text = "";
            return;
        }

        if (_current.CurrentBitmap == null)
        {
            var bmp = await ThumbnailService.LoadFullImageAsync(_current.FullPath, CancellationToken.None);
            if (bmp != null)
            {
                _current.OriginalBitmap = bmp;
                _current.CurrentBitmap = bmp;
                _current.Thumb = MakeSmallThumb(bmp, 120);
            }
        }

        ResetToolControlsSilent();
        ClearCropSelection();
        SyncResizeBoxesFromCurrent();
        RefreshCanvasDisplay();
    }

    private void SyncResizeBoxesFromCurrent()
    {
        if (_current?.CurrentBitmap == null) return;
        _suppressResizeSync = true;
        TxtDecW.Text = _current.CurrentBitmap.PixelWidth.ToString();
        TxtDecH.Text = _current.CurrentBitmap.PixelHeight.ToString();
        SliderDecPct.Value = 100;
        TxtDecPctVal.Text = "100%";
        _suppressResizeSync = false;
    }

    private void ResetToolControlsSilent()
    {
        SlBright.Value = 0; SlContrast.Value = 0; SlSat.Value = 0; SlSharp.Value = 0; SlLevel.Value = 0;
        SlBlur.Value = 0; SlMosaic.Value = 0; SlVignette.Value = 0;
        _selectedFilter = "none";
        TxtSelectedFilter.Text = "선택된 필터: 원본";
        _pendingPreview = null;
    }

    private void RefreshCanvasDisplay()
    {
        if (_current?.CurrentBitmap == null) return;

        BitmapSource baseBmp = _current.CurrentBitmap;
        BitmapSource shown = RbViewOrig.IsChecked == true
            ? (_current.OriginalBitmap ?? baseBmp)
            : (_pendingPreview ?? baseBmp);

        if (RbViewCompare.IsChecked == true)
        {
            SinglePreviewScroll.Visibility = Visibility.Collapsed;
            CompareGrid.Visibility = Visibility.Visible;
            ImgCompareBefore.Source = _current.OriginalBitmap ?? baseBmp;
            ImgCompareAfter.Source = _pendingPreview ?? baseBmp;
        }
        else
        {
            CompareGrid.Visibility = Visibility.Collapsed;
            SinglePreviewScroll.Visibility = Visibility.Visible;
            ImgMainPreview.Source = shown;
            ApplyZoomSizing(shown);
        }

        TxtCurrentFileHeader.Text = $"— {_current.DisplayName}";
        TxtStatusLeft.Text = $"{shown.PixelWidth} × {shown.PixelHeight} px   |   {_current.DisplayName}{(_current.IsModified ? " (수정됨)" : "")}";
        BtnUndo.IsEnabled = _current.UndoStack.Count > 0;
        BtnRedo.IsEnabled = _current.RedoStack.Count > 0;
    }

    private void ApplyZoomSizing(BitmapSource bmp)
    {
        if (_isFitMode)
        {
            ImgMainPreview.Width = double.NaN;
            ImgMainPreview.Height = double.NaN;
            ImgMainPreview.MaxWidth = Math.Max(200, SinglePreviewScroll.ActualWidth - 40);
            ImgMainPreview.MaxHeight = Math.Max(200, SinglePreviewScroll.ActualHeight - 40);
            TxtZoomVal.Text = "맞춤";
        }
        else
        {
            double z = SliderZoom.Value / 100.0;
            ImgMainPreview.MaxWidth = double.PositiveInfinity;
            ImgMainPreview.MaxHeight = double.PositiveInfinity;
            ImgMainPreview.Width = Math.Max(16, bmp.PixelWidth * z);
            ImgMainPreview.Height = Math.Max(16, bmp.PixelHeight * z);
            TxtZoomVal.Text = $"{(int)SliderZoom.Value}%";
        }
    }

    private void ViewMode_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) RefreshCanvasDisplay();
    }

    private void ToolTab_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        PanelToolResize.Visibility = TabResize.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelToolCrop.Visibility = TabCrop.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelToolAdjust.Visibility = TabAdjust.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelToolFilter.Visibility = TabFilter.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelToolEffect.Visibility = TabEffect.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelToolText.Visibility = TabText.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        CropOverlayCanvas.Visibility = TabCrop.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ImgMainPreview.Cursor = TabCrop.IsChecked == true ? Cursors.Cross : Cursors.Arrow;

        _pendingPreview = null;
        if (TabText.IsChecked == true) UpdateTextPreview();
        else RefreshCanvasDisplay();
    }

    // --- Tab 1: Resize ---
    private void TxtDecW_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressResizeSync || ChkDecKeepAspect?.IsChecked != true || _current?.CurrentBitmap == null) return;
        if (int.TryParse(TxtDecW.Text, out int w) && w > 0)
        {
            _suppressResizeSync = true;
            int h = Math.Max(1, (int)Math.Round(w * (double)_current.CurrentBitmap.PixelHeight / _current.CurrentBitmap.PixelWidth));
            TxtDecH.Text = h.ToString();
            _suppressResizeSync = false;
        }
    }

    private void TxtDecH_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressResizeSync || ChkDecKeepAspect?.IsChecked != true || _current?.CurrentBitmap == null) return;
        if (int.TryParse(TxtDecH.Text, out int h) && h > 0)
        {
            _suppressResizeSync = true;
            int w = Math.Max(1, (int)Math.Round(h * (double)_current.CurrentBitmap.PixelWidth / _current.CurrentBitmap.PixelHeight));
            TxtDecW.Text = w.ToString();
            _suppressResizeSync = false;
        }
    }

    private void SliderDecPct_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtDecPctVal != null) TxtDecPctVal.Text = $"{(int)e.NewValue}%";
    }

    // --- Tab 2: Crop ---
    private void CropCanvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (TabCrop.IsChecked != true || _current?.CurrentBitmap == null) return;
        _isDraggingCrop = true;
        _cropStartDisp = e.GetPosition(ImgMainPreview);
        ImgMainPreview.CaptureMouse();
    }

    private void CropCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingCrop || _current?.CurrentBitmap == null) return;
        Point cur = e.GetPosition(ImgMainPreview);
        double dispW = ImgMainPreview.ActualWidth;
        double dispH = ImgMainPreview.ActualHeight;
        if (dispW <= 1 || dispH <= 1) return;

        double x1 = Math.Clamp(_cropStartDisp.X, 0, dispW);
        double y1 = Math.Clamp(_cropStartDisp.Y, 0, dispH);
        double x2 = Math.Clamp(cur.X, 0, dispW);
        double y2 = Math.Clamp(cur.Y, 0, dispH);

        double w = Math.Abs(x2 - x1);
        double h = Math.Abs(y2 - y1);

        double ratio = double.TryParse((CmbCropRatio.SelectedItem as ComboBoxItem)?.Tag as string, out double r) ? r : 0;
        if (ratio > 0 && w > 4)
        {
            h = w / ratio;
            if (y1 + h > dispH) { h = dispH - y1; w = h * ratio; }
        }

        double left = Math.Min(x1, x2);
        double top = Math.Min(y1, y2);
        Canvas.SetLeft(CropRectBox, left);
        Canvas.SetTop(CropRectBox, top);
        CropRectBox.Width = Math.Max(1, w);
        CropRectBox.Height = Math.Max(1, h);
        CropRectBox.Visibility = Visibility.Visible;

        double scaleX = _current.CurrentBitmap.PixelWidth / dispW;
        double scaleY = _current.CurrentBitmap.PixelHeight / dispH;
        _cropPixelRect = new Rect(left * scaleX, top * scaleY, w * scaleX, h * scaleY);
        _hasCropRect = _cropPixelRect.Width >= 4 && _cropPixelRect.Height >= 4;
        TxtCropRectInfo.Text = $"{(int)_cropPixelRect.Width} × {(int)_cropPixelRect.Height} px";
    }

    private void CropCanvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingCrop) return;
        _isDraggingCrop = false;
        ImgMainPreview.ReleaseMouseCapture();
    }

    private void CmbCropRatio_SelectionChanged(object sender, SelectionChangedEventArgs e) { }

    private void BtnClearCrop_Click(object sender, RoutedEventArgs e) => ClearCropSelection();

    private void ClearCropSelection()
    {
        _hasCropRect = false;
        if (CropRectBox != null) CropRectBox.Visibility = Visibility.Collapsed;
        if (TxtCropRectInfo != null) TxtCropRectInfo.Text = "이미지 위를 드래그하세요";
    }

    // --- Tab 3: Adjust ---
    private void AdjustSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _current?.CurrentBitmap == null) return;
        ValBright.Text = ((int)SlBright.Value).ToString();
        ValContrast.Text = ((int)SlContrast.Value).ToString();
        ValSat.Text = ((int)SlSat.Value).ToString();
        ValSharp.Text = ((int)SlSharp.Value).ToString();
        ValLevel.Text = $"{SlLevel.Value:F1}°";

        _pendingPreview = ApplyAdjustments(_current.CurrentBitmap,
            (int)SlBright.Value, (int)SlContrast.Value, (int)SlSat.Value, (int)SlSharp.Value, SlLevel.Value);
        RefreshCanvasDisplay();
    }

    private void BtnResetAdjust_Click(object sender, RoutedEventArgs e)
    {
        SlBright.Value = 0; SlContrast.Value = 0; SlSat.Value = 0; SlSharp.Value = 0; SlLevel.Value = 0;
        _pendingPreview = null;
        RefreshCanvasDisplay();
    }

    // --- Tab 4: Filters ---
    private void FilterBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_current?.CurrentBitmap == null || sender is not Button btn) return;
        _selectedFilter = btn.Tag as string ?? "none";
        TxtSelectedFilter.Text = $"선택된 필터: {btn.Content}";
        _pendingPreview = _selectedFilter == "none"
            ? null
            : ApplyFilterPreset(_current.CurrentBitmap, _selectedFilter);
        RefreshCanvasDisplay();
    }

    // --- Tab 5: Effects ---
    private void EffectSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _current?.CurrentBitmap == null) return;
        ValBlur.Text = ((int)SlBlur.Value).ToString();
        ValMosaic.Text = ((int)SlMosaic.Value).ToString();
        ValVignette.Text = $"{(int)SlVignette.Value}%";

        _pendingPreview = ApplyEffects(_current.CurrentBitmap, (int)SlBlur.Value, (int)SlMosaic.Value, (int)SlVignette.Value);
        RefreshCanvasDisplay();
    }

    private void BtnResetEffect_Click(object sender, RoutedEventArgs e)
    {
        SlBlur.Value = 0; SlMosaic.Value = 0; SlVignette.Value = 0;
        _pendingPreview = null;
        RefreshCanvasDisplay();
    }

    // --- Tab 6: Text Overlay ---
    private void TextOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || TabText.IsChecked != true) return;
        ValFontSize.Text = $"{(int)SlFontSize.Value} px";
        ValTextX.Text = $"{(int)SlTextX.Value}%";
        ValTextY.Text = $"{(int)SlTextY.Value}%";
        UpdateTextPreview();
    }

    private void UpdateTextPreview()
    {
        if (_current?.CurrentBitmap == null) return;
        _pendingPreview = ApplyTextOverlay(_current.CurrentBitmap);
        RefreshCanvasDisplay();
    }

    private BitmapSource ApplyTextOverlay(BitmapSource src)
    {
        string text = TxtOverlayText.Text;
        if (string.IsNullOrWhiteSpace(text)) return src;

        double fontSize = SlFontSize.Value;
        bool bold = ChkTextBold.IsChecked == true;
        bool shadow = ChkTextShadow.IsChecked == true;
        string hex = (CmbTextColor.SelectedItem as ComboBoxItem)?.Tag as string ?? "#FFFFFF";
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        double xPct = SlTextX.Value / 100.0;
        double yPct = SlTextY.Value / 100.0;

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawImage(src, new Rect(0, 0, src.PixelWidth, src.PixelHeight));
            var ft = new FormattedText(
                text,
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Malgun Gothic"), FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal),
                fontSize,
                brush,
                1.0);
            ft.TextAlignment = TextAlignment.Center;

            double px = src.PixelWidth * xPct;
            double py = src.PixelHeight * yPct - ft.Height / 2.0;

            if (shadow)
            {
                var sft = new FormattedText(
                    text,
                    System.Globalization.CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    new Typeface(new FontFamily("Malgun Gothic"), FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal),
                    fontSize,
                    new SolidColorBrush(Color.FromArgb(200, 0, 0, 0)),
                    1.0) { TextAlignment = TextAlignment.Center };
                dc.DrawText(sft, new Point(px + 2, py + 2));
                dc.DrawText(sft, new Point(px - 1, py - 1));
            }
            dc.DrawText(ft, new Point(px, py));
        }

        var rtb = new RenderTargetBitmap(src.PixelWidth, src.PixelHeight, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    // --- Commit Current Tool ---
    private BitmapSource? ComputeToolResultFor(BitmapSource src)
    {
        if (TabResize.IsChecked == true)
        {
            double sx, sy;
            if (RbDecResPct.IsChecked == true)
            {
                sx = sy = SliderDecPct.Value / 100.0;
            }
            else
            {
                int tw = int.TryParse(TxtDecW.Text, out int w) ? Math.Clamp(w, 8, 16000) : src.PixelWidth;
                int th = int.TryParse(TxtDecH.Text, out int h) ? Math.Clamp(h, 8, 16000) : src.PixelHeight;
                sx = (double)tw / src.PixelWidth;
                sy = (double)th / src.PixelHeight;
            }
            var tb = new TransformedBitmap(src, new ScaleTransform(sx, sy));
            tb.Freeze();
            return tb;
        }
        if (TabCrop.IsChecked == true)
        {
            if (!_hasCropRect) return null;
            int x = Math.Clamp((int)_cropPixelRect.X, 0, src.PixelWidth - 1);
            int y = Math.Clamp((int)_cropPixelRect.Y, 0, src.PixelHeight - 1);
            int w = Math.Clamp((int)_cropPixelRect.Width, 1, src.PixelWidth - x);
            int h = Math.Clamp((int)_cropPixelRect.Height, 1, src.PixelHeight - y);
            var cb = new CroppedBitmap(src, new Int32Rect(x, y, w, h));
            cb.Freeze();
            return cb;
        }
        if (TabAdjust.IsChecked == true)
            return ApplyAdjustments(src, (int)SlBright.Value, (int)SlContrast.Value, (int)SlSat.Value, (int)SlSharp.Value, SlLevel.Value);
        if (TabFilter.IsChecked == true)
            return ApplyFilterPreset(src, _selectedFilter);
        if (TabEffect.IsChecked == true)
            return ApplyEffects(src, (int)SlBlur.Value, (int)SlMosaic.Value, (int)SlVignette.Value);
        if (TabText.IsChecked == true)
            return ApplyTextOverlay(src);
        return null;
    }

    private void CommitBitmapToPhoto(DecoratePhotoItem photo, BitmapSource nextBmp)
    {
        if (photo.CurrentBitmap != null)
            photo.UndoStack.Push(photo.CurrentBitmap);
        photo.RedoStack.Clear();
        photo.CurrentBitmap = nextBmp;
        photo.Thumb = MakeSmallThumb(nextBmp, 120);
        photo.IsModified = true;
    }

    private void BtnApplyTool_Click(object sender, RoutedEventArgs e)
    {
        if (_current?.CurrentBitmap == null) return;
        var res = ComputeToolResultFor(_current.CurrentBitmap);
        if (res == null) return;
        CommitBitmapToPhoto(_current, res);
        ResetToolControlsSilent();
        ClearCropSelection();
        SyncResizeBoxesFromCurrent();
        RefreshCanvasDisplay();
        TxtStatusRight.Text = "적용 완료! ✔";
    }

    private async void BtnApplyAllPhotos_Click(object sender, RoutedEventArgs e)
    {
        if (_photos.Count == 0) return;
        int applied = 0;
        foreach (var p in _photos)
        {
            if (p.CurrentBitmap == null)
            {
                var bmp = await ThumbnailService.LoadFullImageAsync(p.FullPath, CancellationToken.None);
                if (bmp == null) continue;
                p.OriginalBitmap = bmp;
                p.CurrentBitmap = bmp;
            }
            var res = ComputeToolResultFor(p.CurrentBitmap);
            if (res != null)
            {
                CommitBitmapToPhoto(p, res);
                applied++;
            }
        }
        ResetToolControlsSilent();
        ClearCropSelection();
        SyncResizeBoxesFromCurrent();
        RefreshCanvasDisplay();
        TxtStatusRight.Text = $"모든 사진({applied}개)에 일괄 적용 완료! ✨";
    }

    // --- Undo / Redo / Reset / Quick Rotate / Zoom ---
    private void BtnUndo_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null || _current.UndoStack.Count == 0) return;
        if (_current.CurrentBitmap != null) _current.RedoStack.Push(_current.CurrentBitmap);
        _current.CurrentBitmap = _current.UndoStack.Pop();
        _current.Thumb = MakeSmallThumb(_current.CurrentBitmap, 120);
        _current.IsModified = _current.UndoStack.Count > 0;
        _pendingPreview = null;
        SyncResizeBoxesFromCurrent();
        RefreshCanvasDisplay();
    }

    private void BtnRedo_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null || _current.RedoStack.Count == 0) return;
        if (_current.CurrentBitmap != null) _current.UndoStack.Push(_current.CurrentBitmap);
        _current.CurrentBitmap = _current.RedoStack.Pop();
        _current.Thumb = MakeSmallThumb(_current.CurrentBitmap, 120);
        _current.IsModified = true;
        _pendingPreview = null;
        SyncResizeBoxesFromCurrent();
        RefreshCanvasDisplay();
    }

    private void BtnResetToOriginal_Click(object sender, RoutedEventArgs e)
    {
        if (_current?.OriginalBitmap == null) return;
        CommitBitmapToPhoto(_current, _current.OriginalBitmap);
        _current.IsModified = false;
        ResetToolControlsSilent();
        SyncResizeBoxesFromCurrent();
        RefreshCanvasDisplay();
    }

    private void BtnQuickRotL_Click(object sender, RoutedEventArgs e) => ApplyQuickTransform(new RotateTransform(-90));
    private void BtnQuickRotR_Click(object sender, RoutedEventArgs e) => ApplyQuickTransform(new RotateTransform(90));
    private void BtnQuickFlip_Click(object sender, RoutedEventArgs e) => ApplyQuickTransform(new ScaleTransform(-1, 1));

    private void ApplyQuickTransform(Transform t)
    {
        if (_current?.CurrentBitmap == null) return;
        var tb = new TransformedBitmap(_current.CurrentBitmap, t);
        tb.Freeze();
        CommitBitmapToPhoto(_current, tb);
        _pendingPreview = null;
        SyncResizeBoxesFromCurrent();
        RefreshCanvasDisplay();
    }

    private void SliderZoom_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _current?.CurrentBitmap == null) return;
        _isFitMode = false;
        ApplyZoomSizing(_pendingPreview ?? _current.CurrentBitmap);
    }

    private void BtnZoomFit_Click(object sender, RoutedEventArgs e)
    {
        if (_current?.CurrentBitmap == null) return;
        _isFitMode = true;
        ApplyZoomSizing(_pendingPreview ?? _current.CurrentBitmap);
    }

    // --- Filmstrip Management ---
    private async void BtnAddPhoto_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "꾸밀 사진 추가",
            Multiselect = true,
            Filter = "이미지 파일|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif;*.tif;*.tiff;*.psd;*.psb;*.clip;*.lip|모든 파일|*.*"
        };
        if (dlg.ShowDialog() != true) return;
        var seen = new HashSet<string>(_photos.Select(x => x.FullPath), StringComparer.OrdinalIgnoreCase);
        foreach (var f in dlg.FileNames)
            if (seen.Add(f)) _photos.Add(new DecoratePhotoItem(f));
        UpdateStripTitle();
        await LoadAllThumbsAsync();
    }

    private void BtnRemovePhoto_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        int idx = _photos.IndexOf(_current);
        _photos.Remove(_current);
        UpdateStripTitle();
        if (_photos.Count > 0) FilmstripList.SelectedIndex = Math.Clamp(idx, 0, _photos.Count - 1);
    }

    private void BtnClearPhotos_Click(object sender, RoutedEventArgs e)
    {
        _photos.Clear();
        _current = null;
        ImgMainPreview.Source = null;
        UpdateStripTitle();
    }

    // --- Save ---
    private void BtnSaveCurrent_Click(object sender, RoutedEventArgs e)
    {
        if (_current?.CurrentBitmap == null) return;
        string path = ResolveSafeSavePath(_current.FullPath, suffixIfNonDirect: "_꾸미기");
        ImageToolsHelper.SaveBitmapWithFormat(_pendingPreview ?? _current.CurrentBitmap, path, 92);
        _current.IsModified = false;
        SavedCount++;
        TxtStatusRight.Text = $"저장됨: {Path.GetFileName(path)} 💾";
    }

    private void BtnSaveAs_Click(object sender, RoutedEventArgs e)
    {
        if (_current?.CurrentBitmap == null) return;
        var dlg = new SaveFileDialog
        {
            Title = "다른 이름으로 저장",
            FileName = Path.GetFileNameWithoutExtension(_current.FullPath) + "_꾸미기.png",
            Filter = "PNG 이미지 (*.png)|*.png|JPG 이미지 (*.jpg)|*.jpg|BMP 이미지 (*.bmp)|*.bmp"
        };
        if (dlg.ShowDialog() != true) return;
        ImageToolsHelper.SaveBitmapWithFormat(_pendingPreview ?? _current.CurrentBitmap, dlg.FileName, 92);
        _current.IsModified = false;
        SavedCount++;
        TxtStatusRight.Text = $"저장됨: {Path.GetFileName(dlg.FileName)} 💾";
    }

    private void BtnSaveAll_Click(object sender, RoutedEventArgs e)
    {
        var modified = _photos.Where(p => p.IsModified && p.CurrentBitmap != null).ToList();
        if (modified.Count == 0 && _current?.CurrentBitmap != null)
            modified.Add(_current);

        int n = 0;
        foreach (var p in modified)
        {
            if (p.CurrentBitmap == null) continue;
            string outDir = Path.Combine(Path.GetDirectoryName(p.FullPath)!, "샴씨꾸미기");
            Directory.CreateDirectory(outDir);
            string ext = Path.GetExtension(p.FullPath).ToLowerInvariant();
            if (ext is not (".png" or ".jpg" or ".jpeg" or ".bmp" or ".tif")) ext = ".png";
            string outPath = Path.Combine(outDir, Path.GetFileNameWithoutExtension(p.FullPath) + ext);
            ImageToolsHelper.SaveBitmapWithFormat(p.CurrentBitmap, outPath, 92);
            p.IsModified = false;
            n++;
        }
        SavedCount += n;
        SiamDialog.ShowInfo(this, "모두 저장 완료", $"{n}개 이미지를 [샴씨꾸미기] 하위 폴더에 안전하게 저장했어요! 🐾", SiamDialogMood.Info);
    }

    private static string ResolveSafeSavePath(string origPath, string suffixIfNonDirect)
    {
        string ext = Path.GetExtension(origPath).ToLowerInvariant();
        if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp") return origPath;
        return Path.Combine(Path.GetDirectoryName(origPath)!, Path.GetFileNameWithoutExtension(origPath) + suffixIfNonDirect + ".png");
    }

    // --- Fast Pure-WPF Pixel Processing ---
    private static BitmapSource ApplyAdjustments(BitmapSource src, int bright, int contrast, int sat, int sharp, double levelDeg)
    {
        BitmapSource work = src;
        if (Math.Abs(levelDeg) > 0.05)
        {
            var rt = new TransformedBitmap(work, new RotateTransform(levelDeg));
            rt.Freeze();
            work = rt;
        }

        if (bright == 0 && contrast == 0 && sat == 0 && sharp == 0) return work;

        var bgra = new FormatConvertedBitmap(work, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth, h = bgra.PixelHeight, stride = w * 4;
        byte[] buf = new byte[stride * h];
        bgra.CopyPixels(buf, stride, 0);

        double bOff = bright * 2.0;
        double cFac = Math.Pow((100.0 + contrast) / 100.0, 2);
        double sFac = (100.0 + sat) / 100.0;

        for (int i = 0; i < buf.Length; i += 4)
        {
            double b = buf[i], g = buf[i + 1], r = buf[i + 2];
            // Brightness & Contrast
            r = ((r - 128.0) * cFac + 128.0) + bOff;
            g = ((g - 128.0) * cFac + 128.0) + bOff;
            b = ((b - 128.0) * cFac + 128.0) + bOff;

            // Saturation
            if (sat != 0)
            {
                double lum = 0.299 * r + 0.587 * g + 0.114 * b;
                r = lum + (r - lum) * sFac;
                g = lum + (g - lum) * sFac;
                b = lum + (b - lum) * sFac;
            }

            buf[i] = ClampByte(b);
            buf[i + 1] = ClampByte(g);
            buf[i + 2] = ClampByte(r);
        }

        if (sharp > 0)
            ApplyUnsharpMask(buf, w, h, stride, sharp / 60.0);

        var wb = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, buf, stride);
        wb.Freeze();
        return wb;
    }

    private static void ApplyUnsharpMask(byte[] buf, int w, int h, int stride, double amount)
    {
        byte[] copy = (byte[])buf.Clone();
        for (int y = 1; y < h - 1; y++)
        {
            int row = y * stride;
            for (int x = 1; x < w - 1; x++)
            {
                int idx = row + x * 4;
                for (int c = 0; c < 3; c++)
                {
                    int blur = (copy[idx - stride + c] + copy[idx + stride + c] + copy[idx - 4 + c] + copy[idx + 4 + c]) >> 2;
                    double v = copy[idx + c] + (copy[idx + c] - blur) * amount;
                    buf[idx + c] = ClampByte(v);
                }
            }
        }
    }

    private static BitmapSource ApplyFilterPreset(BitmapSource src, string preset)
    {
        return preset switch
        {
            "bright" => ApplyAdjustments(src, 22, 8, 10, 0, 0),
            "crisp" => ApplyAdjustments(src, 6, 22, 14, 45, 0),
            "calm" => ApplyAdjustments(src, -5, -10, -28, 0, 0),
            "soft" => ApplyEffects(ApplyAdjustments(src, 14, -12, -10, 0, 0), 2, 0, 15),
            "afternoon" => ApplyColorTint(src, 1.09, 1.02, 0.88, 8),
            "noir" => ApplyAdjustments(src, 0, 26, -100, 15, 0),
            "autumn" => ApplySepia(src),
            _ => src
        };
    }

    private static BitmapSource ApplyColorTint(BitmapSource src, double rm, double gm, double bm, double add)
    {
        var bgra = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth, h = bgra.PixelHeight, stride = w * 4;
        byte[] buf = new byte[stride * h];
        bgra.CopyPixels(buf, stride, 0);
        for (int i = 0; i < buf.Length; i += 4)
        {
            buf[i] = ClampByte(buf[i] * bm + add);
            buf[i + 1] = ClampByte(buf[i + 1] * gm + add);
            buf[i + 2] = ClampByte(buf[i + 2] * rm + add);
        }
        var res = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, buf, stride);
        res.Freeze();
        return res;
    }

    private static BitmapSource ApplySepia(BitmapSource src)
    {
        var bgra = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth, h = bgra.PixelHeight, stride = w * 4;
        byte[] buf = new byte[stride * h];
        bgra.CopyPixels(buf, stride, 0);
        for (int i = 0; i < buf.Length; i += 4)
        {
            double b = buf[i], g = buf[i + 1], r = buf[i + 2];
            buf[i + 2] = ClampByte(r * 0.393 + g * 0.769 + b * 0.189);
            buf[i + 1] = ClampByte(r * 0.349 + g * 0.686 + b * 0.168);
            buf[i] = ClampByte(r * 0.272 + g * 0.534 + b * 0.131);
        }
        var res = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, buf, stride);
        res.Freeze();
        return res;
    }

    private static BitmapSource ApplyEffects(BitmapSource src, int blurRadius, int mosaicSize, int vignettePct)
    {
        if (blurRadius == 0 && mosaicSize == 0 && vignettePct == 0) return src;
        var bgra = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth, h = bgra.PixelHeight, stride = w * 4;
        byte[] buf = new byte[stride * h];
        bgra.CopyPixels(buf, stride, 0);

        if (mosaicSize >= 2)
        {
            int blk = mosaicSize;
            for (int y = 0; y < h; y += blk)
            {
                for (int x = 0; x < w; x += blk)
                {
                    int cx = Math.Min(w - 1, x + blk / 2);
                    int cy = Math.Min(h - 1, y + blk / 2);
                    int cidx = cy * stride + cx * 4;
                    byte cb = buf[cidx], cg = buf[cidx + 1], cr = buf[cidx + 2], ca = buf[cidx + 3];
                    for (int dy = y; dy < Math.Min(h, y + blk); dy++)
                    {
                        int rOff = dy * stride;
                        for (int dx = x; dx < Math.Min(w, x + blk); dx++)
                        {
                            int idx = rOff + dx * 4;
                            buf[idx] = cb; buf[idx + 1] = cg; buf[idx + 2] = cr; buf[idx + 3] = ca;
                        }
                    }
                }
            }
        }

        if (blurRadius >= 1)
        {
            int r = Math.Min(blurRadius, 8);
            byte[] tmp = new byte[buf.Length];
            // Horizontal pass
            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                for (int x = 0; x < w; x++)
                {
                    int sb = 0, sg = 0, sr = 0, sa = 0, cnt = 0;
                    for (int k = -r; k <= r; k++)
                    {
                        int nx = Math.Clamp(x + k, 0, w - 1);
                        int ni = row + nx * 4;
                        sb += buf[ni]; sg += buf[ni + 1]; sr += buf[ni + 2]; sa += buf[ni + 3]; cnt++;
                    }
                    int oi = row + x * 4;
                    tmp[oi] = (byte)(sb / cnt); tmp[oi + 1] = (byte)(sg / cnt);
                    tmp[oi + 2] = (byte)(sr / cnt); tmp[oi + 3] = (byte)(sa / cnt);
                }
            }
            // Vertical pass
            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                for (int x = 0; x < w; x++)
                {
                    int sb = 0, sg = 0, sr = 0, sa = 0, cnt = 0;
                    for (int k = -r; k <= r; k++)
                    {
                        int ny = Math.Clamp(y + k, 0, h - 1);
                        int ni = ny * stride + x * 4;
                        sb += tmp[ni]; sg += tmp[ni + 1]; sr += tmp[ni + 2]; sa += tmp[ni + 3]; cnt++;
                    }
                    int oi = row + x * 4;
                    buf[oi] = (byte)(sb / cnt); buf[oi + 1] = (byte)(sg / cnt);
                    buf[oi + 2] = (byte)(sr / cnt); buf[oi + 3] = (byte)(sa / cnt);
                }
            }
        }

        if (vignettePct > 0)
        {
            double strength = vignettePct / 100.0;
            double cx = w / 2.0, cy = h / 2.0;
            double maxD = Math.Sqrt(cx * cx + cy * cy);
            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                double dy = y - cy;
                for (int x = 0; x < w; x++)
                {
                    double dx = x - cx;
                    double norm = Math.Sqrt(dx * dx + dy * dy) / maxD;
                    double dim = 1.0 - strength * Math.Pow(norm, 2.2);
                    if (dim < 0.05) dim = 0.05;
                    int idx = row + x * 4;
                    buf[idx] = ClampByte(buf[idx] * dim);
                    buf[idx + 1] = ClampByte(buf[idx + 1] * dim);
                    buf[idx + 2] = ClampByte(buf[idx + 2] * dim);
                }
            }
        }

        var res = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, buf, stride);
        res.Freeze();
        return res;
    }

    private static byte ClampByte(double v) => v < 0 ? (byte)0 : v > 255 ? (byte)255 : (byte)v;

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control) { BtnUndo_Click(sender, e); e.Handled = true; }
        else if (e.Key == Key.Y && Keyboard.Modifiers == ModifierKeys.Control) { BtnRedo_Click(sender, e); e.Handled = true; }
        else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control) { BtnSaveCurrent_Click(sender, e); e.Handled = true; }
    }
}
