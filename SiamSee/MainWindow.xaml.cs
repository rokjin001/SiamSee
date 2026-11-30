using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;
using SiamCore;
using SiamSee.Models;
using Path = System.IO.Path;

namespace SiamSee;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private readonly ThumbnailService _thumbService = new(maxMemEntries: 900);
    private List<ExplorerItem> _allItems = new();
    private List<ExplorerItem> _visibleItems = new();
    private List<ExplorerItem> _imageItemsOnly = new();
    private readonly List<ExplorerItem> _selectedItems = new();

    private string _currentFolder = "";
    private string? _currentZipPath;
    private string _currentZipSubPath = "";
    private readonly Stack<string> _backStack = new();
    private readonly Stack<string> _forwardStack = new();
    private List<FolderTreeNode> _treeRoots = new();
    private bool _suppressTreeNav;
    private readonly HashSet<string> _visitedFolders = new(StringComparer.OrdinalIgnoreCase);

    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SiamSuite", "siamsee_settings.json");

    private sealed class SiamSeeSettings
    {
        public string? LastFolder { get; set; }
        public List<string> ExpandedFolders { get; set; } = new();
        public bool IsDarkTheme { get; set; }
        public int ViewSizeMode { get; set; } = 1;
        public int SortMode { get; set; } = 0;
        public bool SortDescending { get; set; } = false;
        public string? ArchiverExePath { get; set; }
        public bool EnableFileUndo { get; set; } = false;
        public bool ShowAllFiles { get; set; } = true;
        public bool ShowPreviewPane { get; set; } = true;
        public double ThumbCardWidth { get; set; } = 168;
        public string? GitHubUpdateRepo { get; set; }
    }

    private string? _archiverExePath;
    private bool _enableFileUndo = false;
    private bool _showAllFiles = true;
    private CancellationTokenSource? _sidePreviewCts;

    // Viewer selection box & minimap state
    private bool _isViewerSelecting;
    private Point _viewerSelStart;
    private Rect _viewerSelectionRect;
    private bool _hasViewerSelection;
    private bool _isRightPanning;
    private bool _rightPanMoved;
    private bool _isLeftPanning;
    private bool _leftPanMoved;
    private bool _minimapDismissed;
    private bool _isMinimapDragging;

    // Real-time folder watcher for instant PSD/image thumbnail updates when Photoshop saves!
    private FileSystemWatcher? _folderWatcher;
    private DispatcherTimer? _watcherDebounceTimer;
    private readonly ConcurrentDictionary<string, byte> _pendingModifiedPaths = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _pendingStructuralRefresh;

    private enum FileUndoKind { Move, Copy, Rename, Delete }
    private sealed record FileUndoEntry(string SourcePath, string TargetPath, bool IsDirectory);
    private sealed record FileUndoAction(FileUndoKind Kind, List<FileUndoEntry> Entries);
    private readonly Stack<FileUndoAction> _fileUndoStack = new();
    private static readonly string UndoTrashRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SiamSuite", "UndoTrash");

    // Marquee Rubber-band Selection state
    private bool _isMarqueeActive;
    private Point _marqueeStart;
    private bool _marqueeCtrlAdditive;
    private HashSet<ExplorerItem> _marqueeBaseSelection = new();

    // Clipboard Cut & Drag-Out state
    private List<string> _cutPaths = new();
    private Point _cardDragStart;
    private bool _isCardDragCandidate;
    private bool _isInternalDragging;
    private ExplorerItem? _lastSelectedAnchor;

    // Sort & View Modes
    private int _sortMode = 0; // 0: Name, 1: Date, 2: Size, 3: PSD/CLIP First, 4: Type
    private bool _sortDescending = false;
    private int _viewSizeMode = 1;
    private string _viewDisplayMode = "preview"; // preview, large, icon, compact, details, filmstrip
    private int _lastGridCols = -1;

    // Viewer Mode state
    private int _currentViewerIndex = -1;
    private CancellationTokenSource? _viewerCts;
    private CancellationTokenSource? _prefetchCts;
    private readonly SemaphoreSlim _prefetchGate = new(1, 1);
    private readonly Dictionary<string, BitmapSource> _prefetchCache = new();
    private int _navVersion;
    private bool _isViewerMode;
    private bool _isFullscreen;
    private WindowState _prevWindowState;
    private WindowStyle _prevWindowStyle;
    private Point _dragStart;
    private double _dragStartTx, _dragStartTy;
    private double _zoom = 1.0;
    private double _rotation = 0;
    private bool _flipH;
    private bool _autoFitMode = true;
    private DispatcherTimer? _slideshowTimer;
    private bool _infoPanelVisible = false;

    private double _cardWidth = 168;
    public double CardWidth
    {
        get => _cardWidth;
        set { _cardWidth = value; OnPropertyChanged(); OnPropertyChanged(nameof(CardHeight)); }
    }
    public double CardHeight => Math.Round(_cardWidth * 0.88) + 26;

    public MainWindow(string? initialPath = null)
    {
        InitializeComponent();
        DataContext = this;
        PopulateDriveTree();

        Closed += (_, _) =>
        {
            StopFolderWatcher();
            SaveSettings();
            CleanupUndoTrash();
        };

        Loaded += (_, _) =>
        {
            var settings = LoadSettings();
            if (settings != null)
            {
                if (settings.IsDarkTheme)
                {
                    ThemeManager.ApplyTheme(Application.Current.Resources, true);
                    TxtThemeIcon.Text = "☀️";
                    TxtThemeLabel.Text = "크림모드";
                }
                _viewSizeMode = Math.Clamp(settings.ViewSizeMode, 0, 2);
                (CardWidth, TxtViewModeLabel.Text) = _viewSizeMode switch
                {
                    0 => (208.0, "크게보기"),
                    1 => (168.0, "보통크기"),
                    _ => (132.0, "작게보기")
                };
                _sortMode = Math.Clamp(settings.SortMode, 0, 4);
                _sortDescending = settings.SortDescending;
                UpdateSortMenuUI();
                _archiverExePath = settings.ArchiverExePath;
                MenuCheckUpdate.Header = $"🔄 업데이트 확인 (v{UpdateChecker.CurrentVersion})";
                _enableFileUndo = settings.EnableFileUndo;
                MenuEnableUndo.IsChecked = _enableFileUndo;
                _showAllFiles = settings.ShowAllFiles;
                MenuShowAllFiles.IsChecked = _showAllFiles;
                double savedWidth = Math.Clamp(settings.ThumbCardWidth > 50 ? settings.ThumbCardWidth : 168, 104, 272);
                CardWidth = savedWidth;
                SliderThumbSize.Value = savedWidth;
                TogglePreviewPane.IsChecked = settings.ShowPreviewPane;
                ApplyPreviewPaneVisibility(settings.ShowPreviewPane);
            }

            if (!string.IsNullOrWhiteSpace(initialPath))
                OpenPath(initialPath);
            else if (settings?.LastFolder is { Length: > 0 } last && Directory.Exists(last))
                NavigateTo(last, recordHistory: false);
            else
                NavigateTo(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), recordHistory: false);

            // Background auto-update check (non-blocking, 2s after startup)
            _ = CheckForUpdatesAsync(silentIfUpToDate: true);
        };
    }

    // ==================== SETTINGS & FOLDER TREE ====================

    private SiamSeeSettings? LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return null;
            return JsonSerializer.Deserialize<SiamSeeSettings>(File.ReadAllText(SettingsPath));
        }
        catch { return null; }
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            var expanded = new List<string>();
            CollectExpandedPaths(_treeRoots, expanded, maxCount: 15);
            var data = new SiamSeeSettings
            {
                LastFolder = _currentFolder,
                ExpandedFolders = expanded,
                IsDarkTheme = ThemeManager.IsDark,
                ViewSizeMode = _viewSizeMode,
                SortMode = _sortMode,
                SortDescending = _sortDescending,
                ArchiverExePath = _archiverExePath,
                EnableFileUndo = _enableFileUndo,
                ShowAllFiles = _showAllFiles,
                ShowPreviewPane = TogglePreviewPane.IsChecked == true,
                ThumbCardWidth = CardWidth
            };
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private static void CollectExpandedPaths(IEnumerable<FolderTreeNode> nodes, List<string> result, int maxCount)
    {
        foreach (var n in nodes)
        {
            if (result.Count >= maxCount) return;
            if (n.IsExpanded && !n.IsZip && !string.IsNullOrEmpty(n.FullPath))
            {
                result.Add(n.FullPath);
                CollectExpandedPaths(n.Children, result, maxCount);
            }
        }
    }

    private void PopulateDriveTree()
    {
        var roots = new List<FolderTreeNode>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (!drive.IsReady) continue;
            string label = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                ? drive.Name.TrimEnd('\\')
                : $"{drive.VolumeLabel} ({drive.Name.TrimEnd('\\')})";
            roots.Add(new FolderTreeNode(label, drive.RootDirectory.FullName, isDrive: true));
        }
        _treeRoots = roots;
        FolderTree.ItemsSource = roots;
    }

    private void ExpandTreeToPath(string folderPath, bool selectLeaf)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || _treeRoots.Count == 0) return;

        string normalized = Path.GetFullPath(folderPath).TrimEnd('\\');
        string rootStr = Path.GetPathRoot(normalized) ?? "";
        var rootNode = _treeRoots.FirstOrDefault(r =>
            r.FullPath.Equals(rootStr, StringComparison.OrdinalIgnoreCase));
        if (rootNode == null) return;

        _suppressTreeNav = true;
        try
        {
            rootNode.IsExpanded = true;
            var current = rootNode;

            string relative = normalized.Length > rootStr.Length
                ? normalized.Substring(rootStr.Length)
                : "";
            string[] segments = relative.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);

            foreach (var seg in segments)
            {
                current.LoadChildrenIfNeeded();
                var next = current.Children.FirstOrDefault(c =>
                    !c.IsZip && c.Name.Equals(seg, StringComparison.OrdinalIgnoreCase));
                if (next == null) break;
                next.IsExpanded = true;
                current = next;
            }

            if (selectLeaf)
            {
                ClearTreeSelection(_treeRoots);
                current.IsSelected = true;
                current.IsExpanded = true;
                var targetNode = current;
                _ = Dispatcher.BeginInvoke(() => BringTreeNodeIntoView(FolderTree, targetNode), DispatcherPriority.Background);
            }
        }
        finally
        {
            _suppressTreeNav = false;
        }
    }

    private static bool BringTreeNodeIntoView(ItemsControl container, FolderTreeNode target)
    {
        if (container == null) return false;
        if (container.ItemContainerGenerator.ContainerFromItem(target) is TreeViewItem direct)
        {
            direct.BringIntoView();
            return true;
        }
        foreach (var item in container.Items)
        {
            if (container.ItemContainerGenerator.ContainerFromItem(item) is TreeViewItem tvi && tvi.IsExpanded)
            {
                tvi.ApplyTemplate();
                if (BringTreeNodeIntoView(tvi, target)) return true;
            }
        }
        return false;
    }

    private static void ClearTreeSelection(IEnumerable<FolderTreeNode> nodes)
    {
        foreach (var n in nodes)
        {
            if (n.IsSelected) n.IsSelected = false;
            if (n.IsExpanded && n.Children.Count > 0)
                ClearTreeSelection(n.Children);
        }
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        if (BtnSettings.ContextMenu != null)
        {
            MenuShowAllFiles.IsChecked = _showAllFiles;
            MenuEnableUndo.IsChecked = _enableFileUndo;
            BtnSettings.ContextMenu.PlacementTarget = BtnSettings;
            BtnSettings.ContextMenu.IsOpen = true;
        }
    }

    private void MenuShowAllFiles_Click(object sender, RoutedEventArgs e)
    {
        _showAllFiles = MenuShowAllFiles.IsChecked;
        SaveSettings();
        ApplyFilterAndRebuildRows();
        UpdateStatusBar();
        TxtStatusRight.Text = _showAllFiles
            ? "모든 파일(EXE·PDF·바로가기 등) 표시 켜짐 📄"
            : "이미지·PSD·ZIP 파일만 표시";
    }

    private void MenuRegisterAssoc_Click(object sender, RoutedEventArgs e)
    {
        var (ok, msg) = FileAssociationHelper.RegisterSiamSeeOpenWith();
        SiamDialog.ShowInfo(this, ok ? "연결 프로그램 & 우클릭 메뉴 등록 완료" : "등록 실패", msg, ok ? SiamDialogMood.Info : SiamDialogMood.Warning);
    }

    private void MenuUnregisterExplorerMenu_Click(object sender, RoutedEventArgs e)
    {
        var (ok, msg) = FileAssociationHelper.UnregisterExplorerContextMenu();
        SiamDialog.ShowInfo(this, ok ? "탐색기 메뉴 해제 완료" : "해제 실패", msg, ok ? SiamDialogMood.Info : SiamDialogMood.Warning);
    }

    private async void MenuCheckUpdate_Click(object sender, RoutedEventArgs e) =>
        await CheckForUpdatesAsync(silentIfUpToDate: false);

    private async Task CheckForUpdatesAsync(bool silentIfUpToDate)
    {
        if (silentIfUpToDate) await Task.Delay(2000);
        var res = await UpdateChecker.CheckLatestAsync(UpdateChecker.DefaultGitHubRepo);
        if (!res.Success)
        {
            if (!silentIfUpToDate)
                SiamDialog.ShowInfo(this, "업데이트 확인", res.ErrorMessage ?? "확인이 실패했습니다.", SiamDialogMood.Warning);
            return;
        }

        if (res.HasUpdate)
        {
            if (SiamDialog.ShowUpdateAvailable(this, res))
            {
                await SiamDialog.RunUpdateWithProgressDialogAsync(this, res);
            }
        }
        else if (!silentIfUpToDate)
        {
            SiamDialog.ShowInfo(this, "최신 버전입니다 🐾",
                $"현재 사용 중인 샴씨 (v{res.CurrentVersion})가 최신 버전이에요!",
                SiamDialogMood.Info);
        }
    }

    private void RightPane_DragOver(object sender, DragEventArgs e)
    {
        if (_isInternalDragging) return;
        if (Directory.Exists(_currentFolder) && e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            bool copy = ShouldCopyOnExternalDrop(e, _currentFolder);
            e.Effects = copy ? DragDropEffects.Copy : DragDropEffects.Move;
            e.Handled = true;
        }
    }

    private void RightPane_Drop(object sender, DragEventArgs e)
    {
        if (_isInternalDragging || !Directory.Exists(_currentFolder)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;

        bool copy = ShouldCopyOnExternalDrop(e, _currentFolder);
        var undoEntries = new List<FileUndoEntry>();

        foreach (var src in files)
        {
            if (src.Equals(_currentFolder, StringComparison.OrdinalIgnoreCase)) continue;
            string? srcParent = Path.GetDirectoryName(src);
            if (!copy && srcParent != null && srcParent.Equals(_currentFolder, StringComparison.OrdinalIgnoreCase))
                continue; // Already in this folder

            try
            {
                string dst = GetUniqueDestinationPath(_currentFolder, Path.GetFileName(src));
                if (File.Exists(src))
                {
                    if (copy) File.Copy(src, dst);
                    else File.Move(src, dst);
                    undoEntries.Add(new FileUndoEntry(src, dst, false));
                }
                else if (Directory.Exists(src) && !_currentFolder.StartsWith(src + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    if (copy) CopyDirectory(src, dst);
                    else Directory.Move(src, dst);
                    undoEntries.Add(new FileUndoEntry(src, dst, true));
                }
            }
            catch { }
        }

        e.Handled = true;
        if (undoEntries.Count > 0)
        {
            RecordFileUndo(copy ? FileUndoKind.Copy : FileUndoKind.Move, undoEntries);
            NavigateTo(_currentFolder, recordHistory: false);
            TxtStatusRight.Text = $"{undoEntries.Count}개 항목을 현재 폴더로 {(copy ? "복사" : "이동")}했습니다! 📂";
        }
    }

    private static bool ShouldCopyOnExternalDrop(DragEventArgs e, string destFolder)
    {
        if ((e.KeyStates & DragDropKeyStates.ControlKey) != 0) return true;
        if ((e.KeyStates & DragDropKeyStates.ShiftKey) != 0) return false;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            string? srcRoot = Path.GetPathRoot(files[0]);
            string? dstRoot = Path.GetPathRoot(destFolder);
            if (!string.Equals(srcRoot, dstRoot, StringComparison.OrdinalIgnoreCase))
                return true; // Different drive -> Windows default is Copy
        }
        return false; // Same drive -> Windows default is Move
    }

    private void MenuEnableUndo_Click(object sender, RoutedEventArgs e)
    {
        _enableFileUndo = MenuEnableUndo.IsChecked;
        if (!_enableFileUndo) _fileUndoStack.Clear();
        SaveSettings();
        TxtStatusRight.Text = _enableFileUndo
            ? "파일 되돌리기(Ctrl+Z) 켜짐 ↩"
            : "파일 되돌리기(Ctrl+Z) 꺼짐";
    }

    private static void CleanupUndoTrash()
    {
        try
        {
            if (Directory.Exists(UndoTrashRoot))
                Directory.Delete(UndoTrashRoot, recursive: true);
        }
        catch { }
    }

    private void RecordFileUndo(FileUndoKind kind, List<FileUndoEntry> entries)
    {
        if (!_enableFileUndo || entries.Count == 0) return;
        _fileUndoStack.Push(new FileUndoAction(kind, entries));
    }

    private void UndoLastFileOperation()
    {
        if (!_enableFileUndo || _fileUndoStack.Count == 0) return;
        var action = _fileUndoStack.Pop();
        int restored = 0;

        foreach (var entry in action.Entries)
        {
            try
            {
                switch (action.Kind)
                {
                    case FileUndoKind.Move:
                    case FileUndoKind.Rename:
                        if (!entry.IsDirectory && File.Exists(entry.TargetPath))
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(entry.SourcePath)!);
                            File.Move(entry.TargetPath, entry.SourcePath, overwrite: true);
                            restored++;
                        }
                        else if (entry.IsDirectory && Directory.Exists(entry.TargetPath))
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(entry.SourcePath)!);
                            Directory.Move(entry.TargetPath, entry.SourcePath);
                            restored++;
                        }
                        break;

                    case FileUndoKind.Copy:
                        if (!entry.IsDirectory && File.Exists(entry.TargetPath))
                        {
                            File.Delete(entry.TargetPath);
                            restored++;
                        }
                        else if (entry.IsDirectory && Directory.Exists(entry.TargetPath))
                        {
                            Directory.Delete(entry.TargetPath, recursive: true);
                            restored++;
                        }
                        break;

                    case FileUndoKind.Delete:
                        // TargetPath = backup path in UndoTrash, SourcePath = original path
                        if (!entry.IsDirectory && File.Exists(entry.TargetPath))
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(entry.SourcePath)!);
                            File.Move(entry.TargetPath, entry.SourcePath, overwrite: true);
                            restored++;
                        }
                        else if (entry.IsDirectory && Directory.Exists(entry.TargetPath))
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(entry.SourcePath)!);
                            Directory.Move(entry.TargetPath, entry.SourcePath);
                            restored++;
                        }
                        break;
                }
            }
            catch { }
        }

        if (restored > 0)
        {
            NavigateTo(_currentFolder, recordHistory: false);
            TxtStatusRight.Text = $"되돌리기 완료 ({restored}개 항목 복구됨) ↩";
        }
    }

    // ==================== LEFT TREE DRAG-DROP MOVE ====================

    private void TreeItem_DragOver(object sender, DragEventArgs e)
    {
        if (sender is TreeViewItem tvi && tvi.DataContext is FolderTreeNode node &&
            !node.IsZip && !string.IsNullOrEmpty(node.FullPath) &&
            e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            bool copy = (e.KeyStates & DragDropKeyStates.ControlKey) != 0;
            e.Effects = copy ? DragDropEffects.Copy : DragDropEffects.Move;
            e.Handled = true;
        }
    }

    private void TreeItem_Drop(object sender, DragEventArgs e)
    {
        if (sender is not TreeViewItem tvi || tvi.DataContext is not FolderTreeNode node ||
            node.IsZip || string.IsNullOrEmpty(node.FullPath))
            return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0)
            return;

        bool copy = (e.KeyStates & DragDropKeyStates.ControlKey) != 0;
        var undoEntries = new List<FileUndoEntry>();

        foreach (var src in files)
        {
            if (src.Equals(node.FullPath, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                string dst = GetUniqueDestinationPath(node.FullPath, Path.GetFileName(src));
                if (File.Exists(src))
                {
                    if (copy) File.Copy(src, dst);
                    else File.Move(src, dst);
                    undoEntries.Add(new FileUndoEntry(src, dst, false));
                }
                else if (Directory.Exists(src) && !node.FullPath.StartsWith(src + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    if (copy) CopyDirectory(src, dst);
                    else Directory.Move(src, dst);
                    undoEntries.Add(new FileUndoEntry(src, dst, true));
                }
            }
            catch { }
        }

        e.Handled = true;
        if (undoEntries.Count > 0)
        {
            RecordFileUndo(copy ? FileUndoKind.Copy : FileUndoKind.Move, undoEntries);
            NavigateTo(_currentFolder, recordHistory: false);
            TxtStatusRight.Text = $"{undoEntries.Count}개 항목을 '{node.Name}' 폴더로 {(copy ? "복사" : "이동")}했습니다!";
        }
    }

    // ==================== MARQUEE RUBBER-BAND SELECTION ====================

    private static bool IsDescendantOfCardOrScrollbar(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is System.Windows.Controls.Primitives.ScrollBar) return true;
            if (source is Border { Name: "CardBorder" }) return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private void ThumbListBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsDescendantOfCardOrScrollbar(e.OriginalSource as DependencyObject)) return;

        _isMarqueeActive = true;
        _marqueeStart = e.GetPosition(RightPaneHost);
        _marqueeCtrlAdditive = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        _marqueeBaseSelection = _marqueeCtrlAdditive ? new HashSet<ExplorerItem>(_selectedItems) : new HashSet<ExplorerItem>();

        if (!_marqueeCtrlAdditive)
        {
            foreach (var s in _selectedItems) s.IsSelected = false;
            _selectedItems.Clear();
            UpdateStatusBar();
        }

        Canvas.SetLeft(MarqueeBox, _marqueeStart.X);
        Canvas.SetTop(MarqueeBox, _marqueeStart.Y);
        MarqueeBox.Width = 0;
        MarqueeBox.Height = 0;
        MarqueeBox.Visibility = Visibility.Visible;
        ThumbListBox.CaptureMouse();
    }

    private void ThumbListBox_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isMarqueeActive || e.LeftButton != MouseButtonState.Pressed) return;

        Point cur = e.GetPosition(RightPaneHost);
        double x = Math.Min(_marqueeStart.X, cur.X);
        double y = Math.Min(_marqueeStart.Y, cur.Y);
        double w = Math.Abs(cur.X - _marqueeStart.X);
        double h = Math.Abs(cur.Y - _marqueeStart.Y);

        Canvas.SetLeft(MarqueeBox, x);
        Canvas.SetTop(MarqueeBox, y);
        MarqueeBox.Width = w;
        MarqueeBox.Height = h;

        var selRect = new Rect(x, y, w, h);
        var hitItems = new HashSet<ExplorerItem>(_marqueeBaseSelection);

        FindIntersectingCards(ThumbListBox, selRect, hitItems);

        foreach (var old in _selectedItems.ToList())
        {
            if (!hitItems.Contains(old))
            {
                old.IsSelected = false;
                _selectedItems.Remove(old);
            }
        }
        foreach (var hit in hitItems)
        {
            if (hit.IsParent) continue;
            if (!hit.IsSelected)
            {
                hit.IsSelected = true;
                _selectedItems.Add(hit);
            }
        }
        UpdateStatusBar();
    }

    private void ThumbListBox_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isMarqueeActive) return;
        _isMarqueeActive = false;
        MarqueeBox.Visibility = Visibility.Collapsed;
        ThumbListBox.ReleaseMouseCapture();
    }

    private void FindIntersectingCards(DependencyObject parent, Rect selRect, HashSet<ExplorerItem> result)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is Border { Name: "CardBorder", DataContext: ExplorerItem item } card)
            {
                if (!item.IsParent)
                {
                    var topLeft = card.TranslatePoint(new Point(0, 0), RightPaneHost);
                    var cardRect = new Rect(topLeft, new Size(card.ActualWidth, card.ActualHeight));
                    if (selRect.IntersectsWith(cardRect))
                        result.Add(item);
                }
            }
            else
            {
                FindIntersectingCards(child, selRect, result);
            }
        }
    }

    private void FolderTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_suppressTreeNav) return;
        if (e.NewValue is FolderTreeNode node && !string.IsNullOrEmpty(node.FullPath))
        {
            if (node.IsZip)
            {
                if (ZipImageHelper.IsBrowsableZip(node.FullPath))
                    NavigateToZip(node.FullPath, recordHistory: true);
                else
                    try { Process.Start(new ProcessStartInfo(node.FullPath) { UseShellExecute = true }); } catch { }
                return;
            }
            node.IsExpanded = true;
            if (!node.FullPath.Equals(_currentFolder, StringComparison.OrdinalIgnoreCase))
                NavigateTo(node.FullPath, recordHistory: true);
        }
    }

    // ==================== REAL-TIME FOLDER WATCHER ====================

    private void StartFolderWatcher(string folderPath)
    {
        StopFolderWatcher();
        if (!Directory.Exists(folderPath)) return;

        try
        {
            _watcherDebounceTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
            _watcherDebounceTimer.Tick -= WatcherDebounceTimer_Tick;
            _watcherDebounceTimer.Tick += WatcherDebounceTimer_Tick;

            var fsw = new FileSystemWatcher(folderPath)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.DirectoryName,
                EnableRaisingEvents = true
            };
            fsw.Changed += OnWatchedFileChanged;
            fsw.Created += OnWatchedStructureChanged;
            fsw.Deleted += OnWatchedStructureChanged;
            fsw.Renamed += OnWatchedRenamed;
            _folderWatcher = fsw;
        }
        catch { }
    }

    private void StopFolderWatcher()
    {
        if (_folderWatcher != null)
        {
            try
            {
                _folderWatcher.EnableRaisingEvents = false;
                _folderWatcher.Dispose();
            }
            catch { }
            _folderWatcher = null;
        }
        _watcherDebounceTimer?.Stop();
        _pendingModifiedPaths.Clear();
        _pendingStructuralRefresh = false;
    }

    private static bool IsTempArtifact(string? path)
    {
        if (string.IsNullOrEmpty(path)) return true;
        string name = Path.GetFileName(path);
        return name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("~$", StringComparison.Ordinal) ||
               name.StartsWith("~PST", StringComparison.OrdinalIgnoreCase);
    }

    private void OnWatchedFileChanged(object sender, FileSystemEventArgs e)
    {
        if (IsTempArtifact(e.FullPath)) return;
        _pendingModifiedPaths[e.FullPath] = 1;
        TriggerWatcherDebounce();
    }

    private void OnWatchedStructureChanged(object sender, FileSystemEventArgs e)
    {
        if (IsTempArtifact(e.FullPath)) return;
        // Photoshop often deletes & recreates or renames temp->psd; track both
        _pendingModifiedPaths[e.FullPath] = 1;
        _pendingStructuralRefresh = true;
        TriggerWatcherDebounce();
    }

    private void OnWatchedRenamed(object sender, RenamedEventArgs e)
    {
        if (IsTempArtifact(e.FullPath) && IsTempArtifact(e.OldFullPath)) return;
        // Photoshop atomic save: renames ~PSTxxxx.tmp -> actual.psd!
        if (!IsTempArtifact(e.FullPath))
            _pendingModifiedPaths[e.FullPath] = 1;
        if (!IsTempArtifact(e.OldFullPath))
            _pendingStructuralRefresh = true;
        TriggerWatcherDebounce();
    }

    private void TriggerWatcherDebounce()
    {
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (_watcherDebounceTimer == null) return;
            _watcherDebounceTimer.Stop();
            _watcherDebounceTimer.Start();
        });
    }

    private void WatcherDebounceTimer_Tick(object? sender, EventArgs e)
    {
        _watcherDebounceTimer?.Stop();
        if (!Directory.Exists(_currentFolder) || !string.IsNullOrEmpty(_currentZipPath)) return;
        if (_isMarqueeActive || _isInternalDragging) return;

        var modified = _pendingModifiedPaths.Keys.ToList();
        _pendingModifiedPaths.Clear();
        bool needStructural = _pendingStructuralRefresh;
        _pendingStructuralRefresh = false;

        // Check if all modified paths already exist in _allItems (in-place Photoshop save -> zero scroll jump!)
        bool hasNewOrMissing = needStructural;
        if (hasNewOrMissing)
        {
            // Verify whether any file was actually added or removed (ignore Photoshop tmp->existing.psd atomic saves)
            try
            {
                var diskNames = new HashSet<string>(
                    Directory.EnumerateFileSystemEntries(_currentFolder)
                        .Where(p => !IsTempArtifact(p))
                        .Select(p => Path.GetFileName(p)),
                    StringComparer.OrdinalIgnoreCase);
                var currentNames = new HashSet<string>(
                    _allItems.Where(x => !x.IsParent).Select(x => Path.GetFileName(x.FullPath)),
                    StringComparer.OrdinalIgnoreCase);

                bool onlyExistingModified = modified.Count > 0 &&
                    modified.All(p => currentNames.Contains(Path.GetFileName(p)) && File.Exists(p)) &&
                    diskNames.Count == currentNames.Count;
                if (onlyExistingModified) hasNewOrMissing = false;
            }
            catch { }
        }

        if (hasNewOrMissing)
        {
            // Preserve currently selected path across refresh
            string? selPath = _selectedItems.LastOrDefault()?.FullPath;
            foreach (var p in modified) _prefetchCache.Remove(p);
            NavigateTo(_currentFolder, recordHistory: false);
            if (!string.IsNullOrEmpty(selPath))
            {
                _ = Dispatcher.BeginInvoke(() =>
                {
                    var match = _visibleItems.FirstOrDefault(x => x.FullPath.Equals(selPath, StringComparison.OrdinalIgnoreCase));
                    if (match != null) SelectItem(match, ctrl: false);
                }, DispatcherPriority.Background);
            }
            return;
        }

        // Fast in-place thumbnail + preview + viewer refresh for modified PSDs/images!
        int updated = 0;
        foreach (var path in modified)
        {
            _prefetchCache.Remove(path);
            var item = _allItems.FirstOrDefault(x => x.FullPath.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (item != null && File.Exists(path))
            {
                item.InvalidateThumbnail();
                item.EnsureThumbnailLoaded(_thumbService, (int)CardWidth + 40);
                updated++;

                if (_selectedItems.LastOrDefault() == item)
                    UpdateSidePreview(item);

                if (_isViewerMode && CurrentViewerItem == item)
                    _ = ShowViewerItemAsync(_currentViewerIndex);
            }
        }

        if (updated > 0)
            TxtStatusRight.Text = $"파일 변경 감지 · 썸네일 자동 갱신됨 ({updated}개) ✨";
    }

    // ==================== NAVIGATION ====================

    private void OpenPath(string path)
    {
        if (Directory.Exists(path))
        {
            NavigateTo(path, recordHistory: true);
        }
        else if (File.Exists(path) && path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            NavigateToZip(path, recordHistory: true);
        }
        else if (File.Exists(path) && ThumbnailService.IsSupportedImage(path))
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                NavigateTo(dir, recordHistory: true, selectAndOpenFile: path);
        }
    }

    private string CurrentLocationToken =>
        !string.IsNullOrEmpty(_currentZipPath) ? $"{_currentZipPath}|{_currentZipSubPath}" : _currentFolder;

    private void NavigateByToken(string token, bool recordHistory)
    {
        int bar = token.IndexOf('|');
        if (bar > 0)
        {
            string zp = token.Substring(0, bar);
            string sub = token.Substring(bar + 1);
            if (File.Exists(zp)) { NavigateToZip(zp, sub, recordHistory); return; }
        }
        if (File.Exists(token) && token.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            NavigateToZip(token, "", recordHistory);
        else if (Directory.Exists(token))
            NavigateTo(token, recordHistory);
    }

    private async void NavigateToZip(string zipPath, string subPath = "", bool recordHistory = true)
    {
        if (!File.Exists(zipPath)) return;
        int myVer = Interlocked.Increment(ref _navVersion);
        string normSub = ZipImageHelper.NormalizeSubPath(subPath);
        string newToken = $"{zipPath}|{normSub}";

        if (recordHistory && !string.IsNullOrEmpty(CurrentLocationToken) &&
            !CurrentLocationToken.Equals(newToken, StringComparison.OrdinalIgnoreCase))
        {
            _backStack.Push(CurrentLocationToken);
            _forwardStack.Clear();
        }

        foreach (var old in _allItems) old.CancelLoad();
        _prefetchCts?.Cancel();
        _prefetchCache.Clear();
        _selectedItems.Clear();

        _currentZipPath = zipPath;
        _currentZipSubPath = normSub;
        _currentFolder = zipPath;
        StopFolderWatcher();
        TxtFolderPath.Text = string.IsNullOrEmpty(normSub)
            ? zipPath
            : $"{zipPath}\\{normSub.TrimEnd('/').Replace('/', '\\')}";
        UpdateNavButtons();
        TxtStatusRight.Text = "ZIP 폴더 읽는 중...";

        var sw = Stopwatch.StartNew();
        var (folders, files) = await Task.Run(() => ZipImageHelper.ListAtSubPath(zipPath, normSub));
        sw.Stop();
        if (myVer != _navVersion) return;

        var items = new List<ExplorerItem>(folders.Count + files.Count + 1);
        if (string.IsNullOrEmpty(normSub))
        {
            string? parentDir = Path.GetDirectoryName(zipPath);
            if (!string.IsNullOrEmpty(parentDir))
                items.Add(ExplorerItem.CreateParent(parentDir));
        }
        else
        {
            items.Add(ExplorerItem.CreateZipParent(zipPath, ZipImageHelper.GetParentSubPath(normSub)));
        }

        foreach (var f in folders) items.Add(ExplorerItem.FromZipFolder(zipPath, f));
        foreach (var img in files) items.Add(ExplorerItem.FromZipEntry(zipPath, img));

        _allItems = items;
        ApplyFilterAndRebuildRows();
        UpdateStatusBar(sw.ElapsedMilliseconds);
        TxtStatusRight.Text = $"ZIP 내부 (폴더 {folders.Count} · 이미지 {files.Count}) · {sw.ElapsedMilliseconds}ms";

        if (_isViewerMode) ExitViewerMode();
    }

    private async void NavigateTo(string folderPath, bool recordHistory, string? selectAndOpenFile = null)
    {
        if (!Directory.Exists(folderPath)) return;
        int myVer = Interlocked.Increment(ref _navVersion);

        if (recordHistory && !string.IsNullOrEmpty(CurrentLocationToken) &&
            !CurrentLocationToken.Equals(folderPath, StringComparison.OrdinalIgnoreCase))
        {
            _backStack.Push(CurrentLocationToken);
            _forwardStack.Clear();
        }

        foreach (var old in _allItems) old.CancelLoad();
        _prefetchCts?.Cancel();
        _prefetchCache.Clear();
        _selectedItems.Clear();

        _currentZipPath = null;
        _currentZipSubPath = "";
        _currentFolder = folderPath;
        _visitedFolders.Add(folderPath);
        TxtFolderPath.Text = folderPath;
        ExpandTreeToPath(folderPath, selectLeaf: true);
        SaveSettings();
        UpdateNavButtons();
        TxtStatusRight.Text = "폴더 읽는 중...";

        var sw = Stopwatch.StartNew();
        var items = await Task.Run(() =>
        {
            var list = new List<ExplorerItem>();
            try
            {
                var dir = new DirectoryInfo(folderPath);
                if (dir.Parent != null)
                    list.Add(ExplorerItem.CreateParent(dir.Parent.FullName));

                foreach (var sub in dir.EnumerateDirectories())
                {
                    if ((sub.Attributes & FileAttributes.Hidden) != 0 || (sub.Attributes & FileAttributes.System) != 0)
                        continue;
                    list.Add(ExplorerItem.FromDirectory(sub));
                }

                foreach (var fi in dir.EnumerateFiles())
                {
                    if ((fi.Attributes & FileAttributes.Hidden) != 0 || (fi.Attributes & FileAttributes.System) != 0) continue;
                    list.Add(ExplorerItem.FromFile(fi));
                }
            }
            catch { }
            return list;
        });
        sw.Stop();
        if (myVer != _navVersion) return;

        _allItems = items;
        ApplyFilterAndRebuildRows();
        UpdateStatusBar(sw.ElapsedMilliseconds);
        StartFolderWatcher(folderPath);

        if (!string.IsNullOrEmpty(selectAndOpenFile))
        {
            int idx = _imageItemsOnly.FindIndex(x =>
                x.FullPath.Equals(selectAndOpenFile, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) EnterViewerMode(idx);
        }
        else if (_isViewerMode)
        {
            ExitViewerMode();
        }
    }

    private void UpdateNavButtons()
    {
        BtnBack.IsEnabled = _backStack.Count > 0;
        BtnForward.IsEnabled = _forwardStack.Count > 0;
        BtnUp.IsEnabled = !string.IsNullOrEmpty(_currentFolder) && Directory.GetParent(_currentFolder) != null;
    }

    private void ApplyFilterAndRebuildRows()
    {
        string query = TxtSearch?.Text?.Trim() ?? "";

        var parent = _allItems.Where(x => x.IsParent).ToList();
        IEnumerable<ExplorerItem> folders = _allItems.Where(x => x.IsFolder);
        IEnumerable<ExplorerItem> files = _allItems.Where(x => !x.IsAnyFolder);

        if (!_showAllFiles)
            files = files.Where(x => !x.IsOtherFile);

        if (!string.IsNullOrEmpty(query))
        {
            folders = folders.Where(x => x.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase));
            files = files.Where(x => x.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        folders = SortExplorerSequence(folders, isFolders: true);
        files = SortExplorerSequence(files, isFolders: false);

        _visibleItems = parent.Concat(folders).Concat(files).ToList();
        _imageItemsOnly = _visibleItems.Where(x => x.IsImage).ToList();
        RebuildVirtualizedRows();
        CompactListBox.ItemsSource = null;
        CompactListBox.ItemsSource = _visibleItems;
        DetailsListView.ItemsSource = null;
        DetailsListView.ItemsSource = _visibleItems;
        FilmstripListBox.ItemsSource = null;
        FilmstripListBox.ItemsSource = _visibleItems;

        bool isEmpty = _visibleItems.Count == 0 || (_visibleItems.Count == 1 && _visibleItems[0].IsParent);
        EmptyOverlay.Visibility = isEmpty && !_isViewerMode && _visibleItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private IEnumerable<ExplorerItem> SortExplorerSequence(IEnumerable<ExplorerItem> seq, bool isFolders)
    {
        return (_sortMode, _sortDescending) switch
        {
            // 1: Modified Date
            (1, false) => seq.OrderBy(x => x.LastWriteTime).ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase),
            (1, true)  => seq.OrderByDescending(x => x.LastWriteTime).ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase),

            // 2: File Size (folders fall back to name asc/desc)
            (2, false) => isFolders
                ? seq.OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
                : seq.OrderBy(x => x.FileSize).ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase),
            (2, true)  => isFolders
                ? seq.OrderByDescending(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
                : seq.OrderByDescending(x => x.FileSize).ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase),

            // 3: PSD / CLIP First
            (3, false) => seq.OrderByDescending(x => x.IsPsd || x.IsClip).ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase),
            (3, true)  => seq.OrderByDescending(x => x.IsPsd || x.IsClip).ThenByDescending(x => x.DisplayName, StringComparer.OrdinalIgnoreCase),

            // 4: Type
            (4, false) => seq.OrderBy(x => x.TypeText, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase),
            (4, true)  => seq.OrderByDescending(x => x.TypeText, StringComparer.OrdinalIgnoreCase).ThenByDescending(x => x.DisplayName, StringComparer.OrdinalIgnoreCase),

            // 0: Name
            (_, true)  => seq.OrderByDescending(x => x.DisplayName, StringComparer.OrdinalIgnoreCase),
            _          => seq.OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
        };
    }

    private void RebuildVirtualizedRows()
    {
        double availWidth = Math.Max(300, ThumbListBox.ActualWidth - 36);
        int cols = Math.Max(1, (int)(availWidth / (CardWidth + 12)));
        _lastGridCols = cols;
        var rows = new List<ThumbnailRow>((_visibleItems.Count + cols - 1) / cols);

        for (int i = 0; i < _visibleItems.Count; i += cols)
        {
            int count = Math.Min(cols, _visibleItems.Count - i);
            rows.Add(new ThumbnailRow(_visibleItems.GetRange(i, count)));
        }
        ThumbListBox.ItemsSource = rows;
    }

    private void UpdateStatusBar(long? scanMs = null)
    {
        int totalNonParent = _visibleItems.Count(x => !x.IsParent);
        int psdCount = _visibleItems.Count(x => x.IsPsd);
        long selBytes = _selectedItems.Sum(x => x.FileSize);

        var primarySel = _selectedItems.LastOrDefault();
        TxtStatusRes.Text = primarySel is { IsImage: true } && !string.IsNullOrEmpty(primarySel.DimensionsText)
            ? primarySel.DimensionsText
            : (primarySel?.IsFolder == true ? "폴더" : "-");

        TxtStatusSel.Text = $"{_selectedItems.Count}개 개체 선택 ({ExplorerItem.FormatSize(selBytes)})";
        TxtStatusTotal.Text = psdCount > 0
            ? $"총 {totalNonParent:N0}개체 (PSD {psdCount:N0}개)"
            : $"총 {totalNonParent:N0}개체";

        if (scanMs.HasValue)
            TxtStatusRight.Text = $"스캔 {scanMs.Value}ms · 초고속 PSD 엔진";

        UpdateSidePreview(primarySel);
    }

    private async void UpdateSidePreview(ExplorerItem? item)
    {
        bool needPreview = TogglePreviewPane?.IsChecked == true || _viewDisplayMode == "filmstrip";
        if (SidePreviewImage == null || !needPreview) return;
        _sidePreviewCts?.Cancel();

        if (item == null || !item.IsImage)
        {
            SidePreviewImage.Source = null;
            PreviewEmptyHint.Visibility = Visibility.Visible;
            TxtPreviewFileName.Text = item?.DisplayName ?? "선택된 파일 없음";
            TxtPreviewMeta.Text = "";
            return;
        }

        PreviewEmptyHint.Visibility = Visibility.Collapsed;
        TxtPreviewFileName.Text = item.DisplayName;
        TxtPreviewMeta.Text = !string.IsNullOrEmpty(item.DimensionsText)
            ? $"{item.DimensionsText} · {item.SizeText}"
            : item.SizeText;

        // Stage 1: instant thumbnail display
        if (item.Thumbnail != null)
        {
            SidePreviewImage.Source = item.Thumbnail;
            if (FilmstripMainImage != null) FilmstripMainImage.Source = item.Thumbnail;
        }

        // Stage 2: load sharper high-res preview asynchronously
        var cts = new CancellationTokenSource();
        _sidePreviewCts = cts;
        try
        {
            var bmp = item.IsZipEntry && item.ZipPath != null && item.ZipEntryName != null
                ? await Task.Run(() => ZipImageHelper.LoadFullImage(item.ZipPath, item.ZipEntryName), cts.Token)
                : await ThumbnailService.LoadFullImageAsync(item.FullPath, cts.Token);

            if (!cts.IsCancellationRequested && bmp != null)
            {
                SidePreviewImage.Source = bmp;
                if (FilmstripMainImage != null) FilmstripMainImage.Source = bmp;
                TxtPreviewMeta.Text = $"{bmp.PixelWidth}×{bmp.PixelHeight} · {item.SizeText}";
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void ApplyPreviewPaneVisibility(bool show)
    {
        if (PreviewPaneCol == null || PreviewSplitterCol == null) return;
        PreviewPaneBorder.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        PreviewSplitter.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        PreviewSplitterCol.Width = show ? new GridLength(5) : new GridLength(0);
        PreviewPaneCol.Width = show ? new GridLength(300) : new GridLength(0);
        if (show) UpdateSidePreview(_selectedItems.LastOrDefault());
    }

    private void TogglePreviewPane_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyPreviewPaneVisibility(TogglePreviewPane.IsChecked == true);
        SaveSettings();
    }

    private void PreviewImage_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount >= 2 && _selectedItems.LastOrDefault() is { IsImage: true } item)
        {
            int idx = _imageItemsOnly.IndexOf(item);
            if (idx >= 0) EnterViewerMode(idx);
        }
    }

    private void SliderThumbSize_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        double val = Math.Round(e.NewValue);
        if (Math.Abs(CardWidth - val) < 1) return;
        CardWidth = val;
        RebuildVirtualizedRows();
    }

    private void BtnThumbZoomOut_Click(object sender, RoutedEventArgs e) =>
        SliderThumbSize.Value = Math.Max(SliderThumbSize.Minimum, SliderThumbSize.Value - 20);

    private void BtnThumbZoomIn_Click(object sender, RoutedEventArgs e) =>
        SliderThumbSize.Value = Math.Min(SliderThumbSize.Maximum, SliderThumbSize.Value + 20);

    private void ThumbListBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            double delta = e.Delta > 0 ? 18 : -18;
            SliderThumbSize.Value = Math.Clamp(SliderThumbSize.Value + delta, SliderThumbSize.Minimum, SliderThumbSize.Maximum);
            e.Handled = true;
        }
    }

    // ==================== CARD INTERACTION & LAZY LOADING ====================

    private void ThumbCard_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ExplorerItem item })
            item.EnsureThumbnailLoaded(_thumbService, (int)CardWidth + 40);
    }

    private void ThumbCard_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is ExplorerItem oldItem) oldItem.CancelLoad();
        if (e.NewValue is ExplorerItem newItem)
            newItem.EnsureThumbnailLoaded(_thumbService, (int)CardWidth + 40);
    }

    private void ThumbCard_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ExplorerItem item })
            item.CancelLoad();
    }

    private void SelectItem(ExplorerItem item, bool ctrl, bool shift = false)
    {
        if (item.IsParent)
        {
            foreach (var s in _selectedItems) s.IsSelected = false;
            _selectedItems.Clear();
            UpdateStatusBar();
            return;
        }

        if (shift && _lastSelectedAnchor != null)
        {
            int a = _visibleItems.IndexOf(_lastSelectedAnchor);
            int b = _visibleItems.IndexOf(item);
            if (a >= 0 && b >= 0)
            {
                if (!ctrl)
                {
                    foreach (var s in _selectedItems) s.IsSelected = false;
                    _selectedItems.Clear();
                }
                int start = Math.Min(a, b), end = Math.Max(a, b);
                for (int i = start; i <= end; i++)
                {
                    var cur = _visibleItems[i];
                    if (cur.IsParent) continue;
                    cur.IsSelected = true;
                    if (!_selectedItems.Contains(cur)) _selectedItems.Add(cur);
                }
                UpdateStatusBar();
                return;
            }
        }

        if (!ctrl)
        {
            foreach (var s in _selectedItems) s.IsSelected = false;
            _selectedItems.Clear();
        }

        if (ctrl && item.IsSelected)
        {
            item.IsSelected = false;
            _selectedItems.Remove(item);
        }
        else
        {
            item.IsSelected = true;
            if (!_selectedItems.Contains(item)) _selectedItems.Add(item);
            _lastSelectedAnchor = item;
        }
        UpdateStatusBar();
    }

    private void ThumbCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ExplorerItem item }) return;
        ThumbListBox.Focus();
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        // If clicking an already-selected item without modifiers, keep multi-selection intact for Drag-Out!
        if (!ctrl && !shift && item.IsSelected && _selectedItems.Count > 1 && e.ClickCount == 1)
        {
            _cardDragStart = e.GetPosition(this);
            _isCardDragCandidate = !item.IsParent;
            return;
        }

        SelectItem(item, ctrl, shift);

        if (e.ClickCount >= 2)
        {
            _isCardDragCandidate = false;
            OpenExplorerItem(item);
        }
        else
        {
            _cardDragStart = e.GetPosition(this);
            _isCardDragCandidate = !item.IsParent;
        }
    }

    private void ThumbCard_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isCardDragCandidate || e.LeftButton != MouseButtonState.Pressed)
        {
            _isCardDragCandidate = false;
            return;
        }

        Point cur = e.GetPosition(this);
        if (Math.Abs(cur.X - _cardDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(cur.Y - _cardDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        _isCardDragCandidate = false;
        if (sender is not FrameworkElement fe || fe.DataContext is not ExplorerItem item || item.IsParent)
            return;

        if (!item.IsSelected) SelectItem(item, ctrl: false);
        var pathList = new List<string>();
        foreach (var x in _selectedItems)
        {
            if (x.IsParent) continue;
            if (x.IsZipEntry && x.ZipPath != null && x.ZipEntryName != null)
            {
                var tmp = ZipImageHelper.ExtractToTempFile(x.ZipPath, x.ZipEntryName);
                if (tmp != null) pathList.Add(tmp);
            }
            else if (File.Exists(x.FullPath) || Directory.Exists(x.FullPath))
            {
                pathList.Add(x.FullPath);
            }
        }
        string[] paths = pathList.ToArray();
        if (paths.Length == 0) return;

        var data = new DataObject(DataFormats.FileDrop, paths);
        _isInternalDragging = true;
        try
        {
            TxtStatusRight.Text = $"{paths.Length}개 파일 드래그 중 (포토샵·탐색기에 놓으세요) 🐾";
            DragDrop.DoDragDrop(fe, data, DragDropEffects.Copy | DragDropEffects.Move);
        }
        finally
        {
            _isInternalDragging = false;
        }
    }

    private void ThumbCard_DragOver(object sender, DragEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ExplorerItem target } &&
            target.IsAnyFolder &&
            e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            bool copy = (e.KeyStates & DragDropKeyStates.ControlKey) != 0;
            e.Effects = copy ? DragDropEffects.Copy : DragDropEffects.Move;
            e.Handled = true;
        }
    }

    private void ThumbCard_Drop(object sender, DragEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ExplorerItem target } || !target.IsAnyFolder)
            return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0)
            return;

        bool copy = (e.KeyStates & DragDropKeyStates.ControlKey) != 0;
        var undoEntries = new List<FileUndoEntry>();
        ExecuteFileTransferBatch(files, target.FullPath, isMove: !copy, undoEntries, skipTargetPath: target.FullPath);

        e.Handled = true;
        if (undoEntries.Count > 0)
        {
            RecordFileUndo(copy ? FileUndoKind.Copy : FileUndoKind.Move, undoEntries);
            NavigateTo(_currentFolder, recordHistory: false);
            TxtStatusRight.Text = $"{undoEntries.Count}개 항목을 '{target.DisplayName}' 폴더로 {(copy ? "복사" : "이동")}했습니다!";
        }
    }

    private void ThumbCard_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ExplorerItem item } && !item.IsSelected)
            SelectItem(item, ctrl: false);
    }

    private void CardContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu) return;
        var item = (menu.PlacementTarget as FrameworkElement)?.DataContext as ExplorerItem
                   ?? _selectedItems.FirstOrDefault();
        if (item == null) return;

        bool isParent = item.IsParent;
        bool isFolder = item.IsFolder;
        bool isZip = item.IsZip;
        bool isZipEntry = item.IsZipEntry;
        bool isLocalImage = item.IsImage && !isZipEntry;
        int selectedLocalImgCount = _selectedItems.Count(x => x.IsImage && !x.IsZipEntry);
        bool hasAnyImage = selectedLocalImgCount > 0;
        string countSuffix = selectedLocalImgCount > 1 ? $" ({selectedLocalImgCount}개)" : "";

        foreach (var obj in menu.Items)
        {
            if (obj is not FrameworkElement fe || fe.Tag is not string tag) continue;

            bool show = tag switch
            {
                "open" => true,
                "slideshow" => isLocalImage || isZipEntry,
                "open_ext" => isLocalImage,
                "sep1" => !isParent,
                "copy" or "cut" or "paste" or "delete" or "rename" => !isParent && !isZipEntry,
                "copy_pixels" => isLocalImage || isZipEntry,
                "sep_img" => hasAnyImage,
                "img_decorate" or "img_batch" or "img_edit" => hasAnyImage,
                "sep_zip" => isZip || isZipEntry,
                "zip_here" or "zip_auto" or "zip_folder" or "zip_jp" or "zip_open" or "zip_config" => isZip,
                "extract_sub" => isZipEntry,
                "extract_here" => isZipEntry,
                "sep_bottom" => !isParent,
                "print" => isLocalImage,
                "props" => !isParent,
                "explorer" => !isParent && !isZipEntry,
                _ => true
            };

            fe.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

            if (fe is MenuItem mi)
            {
                string archName = GetArchiverDisplayName();
                if (tag == "open")
                    mi.Header = isParent ? "상위 폴더로 이동" : isFolder ? "폴더 열기" : item.IsBrowsableZip ? "ZIP 내부 보기" : isZip ? $"{archName}으로 열기" : item.IsOtherFile ? "열기 / 실행" : "크게보기(I)";
                else if (tag == "img_decorate")
                    mi.Header = $"✨ 샴씨 꾸미기로 열기{countSuffix}";
                else if (tag == "img_batch")
                    mi.Header = $"🎨 이미지 일괄편집 마법사{countSuffix}...";
                else if (tag == "zip_folder")
                    mi.Header = $"⚡ {Path.GetFileNameWithoutExtension(item.DisplayName)}\\ 에 풀기(E)";
                else if (tag == "zip_open")
                    mi.Header = $"⚡ {archName}으로 열기";
                else if (tag == "zip_config")
                    mi.Header = $"⚙️ 압축 프로그램 등록/변경 (현재: {archName})";
                else if (tag == "extract_sub")
                    mi.Header = "📦 ZIP 전체 폴더에 압축 풀기";
                else if (tag == "extract_here")
                    mi.Header = "📤 선택한 파일만 추출";
            }
        }
    }

    private void OpenExplorerItem(ExplorerItem item)
    {
        switch (item.Kind)
        {
            case ExplorerItemKind.ParentFolder:
            case ExplorerItemKind.Folder:
                if (item.IsZipEntry && item.ZipPath != null)
                    NavigateToZip(item.ZipPath, item.ZipEntryName ?? "", recordHistory: true);
                else
                    NavigateTo(item.FullPath, recordHistory: true);
                break;
            case ExplorerItemKind.Zip:
                if (item.IsBrowsableZip)
                    NavigateToZip(item.FullPath, "", recordHistory: true);
                else
                    _ = RunExternalArchiverAsync("open");
                break;
            case ExplorerItemKind.OtherFile:
                try { Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true }); }
                catch (Exception ex) { SiamDialog.ShowInfo(this, "실행 오류", $"파일을 열 수 없습니다: {ex.Message}", SiamDialogMood.Warning); }
                break;
            case ExplorerItemKind.Image:
                int idx = _imageItemsOnly.IndexOf(item);
                if (idx >= 0) EnterViewerMode(idx);
                break;
        }
    }

    // ==================== FILE OPERATIONS (COPY / CUT / PASTE / DELETE / RENAME) ====================

    private void EmptySpaceContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        bool isRealFolder = Directory.Exists(_currentFolder) && string.IsNullOrEmpty(_currentZipPath);
        MenuEmptyNewFolder.IsEnabled = isRealFolder;
        MenuEmptyPaste.IsEnabled = isRealFolder && Clipboard.ContainsFileDropList();
    }

    private void BtnNewFolder_Click(object sender, RoutedEventArgs e)
    {
        if (!Directory.Exists(_currentFolder) || !string.IsNullOrEmpty(_currentZipPath)) return;

        string defaultName = "새 폴더";
        int idx = 2;
        while (Directory.Exists(Path.Combine(_currentFolder, defaultName)))
            defaultName = $"새 폴더 ({idx++})";

        string? name = SiamDialog.ShowInputBox(
            this,
            "새 폴더 생성",
            "생성할 폴더 이름을 입력하세요:",
            defaultName,
            "📁 만들기");

        if (string.IsNullOrWhiteSpace(name)) return;
        try
        {
            string target = Path.Combine(_currentFolder, name.Trim());
            if (Directory.Exists(target))
            {
                SiamDialog.ShowInfo(this, "폴더 생성", "같은 이름의 폴더가 이미 존재합니다.", SiamDialogMood.Warning);
                return;
            }
            Directory.CreateDirectory(target);
            NavigateTo(_currentFolder, recordHistory: false);
            TxtStatusRight.Text = $"새 폴더 생성됨: {name.Trim()} 📁";
        }
        catch (Exception ex)
        {
            SiamDialog.ShowInfo(this, "폴더 생성 오류", $"폴더를 만들 수 없습니다: {ex.Message}", SiamDialogMood.Warning);
        }
    }

    private void BtnCopyFiles_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedItems.Count == 0) return;
        _cutPaths.Clear();
        var col = new StringCollection();
        foreach (var item in _selectedItems) col.Add(item.FullPath);
        Clipboard.SetFileDropList(col);
        TxtStatusRight.Text = $"{_selectedItems.Count}개 항목 복사됨 📋";
    }

    private void BtnCutFiles_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedItems.Count == 0) return;
        _cutPaths = _selectedItems.Select(x => x.FullPath).ToList();
        var col = new StringCollection();
        foreach (var p in _cutPaths) col.Add(p);
        Clipboard.SetFileDropList(col);
        TxtStatusRight.Text = $"{_cutPaths.Count}개 항목 잘라내기 준비됨 ✂️";
    }

    private void BtnPasteFiles_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_currentFolder) || !Clipboard.ContainsFileDropList()) return;
        var dropList = Clipboard.GetFileDropList();
        var sources = new List<string>(dropList.Count);
        foreach (string? s in dropList)
            if (!string.IsNullOrEmpty(s)) sources.Add(s);

        bool isCut = _cutPaths.Count > 0;
        var undoEntries = new List<FileUndoEntry>();
        ExecuteFileTransferBatch(sources, _currentFolder, isMove: isCut, undoEntries);

        if (isCut) _cutPaths.Clear();
        if (undoEntries.Count > 0)
        {
            RecordFileUndo(isCut ? FileUndoKind.Move : FileUndoKind.Copy, undoEntries);
            NavigateTo(_currentFolder, recordHistory: false);
            TxtStatusRight.Text = $"{undoEntries.Count}개 항목 {(isCut ? "이동" : "붙여넣기")} 완료!";
        }
    }

    private void ExecuteFileTransferBatch(
        IReadOnlyList<string> sources,
        string destFolder,
        bool isMove,
        List<FileUndoEntry> undoEntries,
        string? skipTargetPath = null)
    {
        FileConflictAction? rememberedAction = null;

        for (int i = 0; i < sources.Count; i++)
        {
            string src = sources[i];
            if (string.IsNullOrEmpty(src)) continue;
            if (!string.IsNullOrEmpty(skipTargetPath) && src.Equals(skipTargetPath, StringComparison.OrdinalIgnoreCase))
                continue;

            bool isFile = File.Exists(src);
            bool isDir = !isFile && Directory.Exists(src);
            if (!isFile && !isDir) continue;
            if (isDir && destFolder.StartsWith(src + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                string name = Path.GetFileName(src);
                string dst = Path.Combine(destFolder, name);
                bool exists = File.Exists(dst) || Directory.Exists(dst);
                bool isSamePath = src.Equals(dst, StringComparison.OrdinalIgnoreCase);

                if (isMove && isSamePath)
                    continue; // Moving a file onto itself is a no-op

                bool overwrite = false;
                if (exists)
                {
                    FileConflictAction action;
                    if (rememberedAction.HasValue && !(isSamePath && rememberedAction.Value == FileConflictAction.Overwrite))
                    {
                        action = rememberedAction.Value;
                    }
                    else
                    {
                        int remaining = sources.Count - i;
                        var res = SiamDialog.ShowFileConflict(this, src, dst, remaining);
                        action = res.Action;
                        if (res.ApplyToAll && action != FileConflictAction.Cancel)
                            rememberedAction = action;
                    }

                    if (action == FileConflictAction.Cancel)
                        break;
                    if (action == FileConflictAction.Skip)
                        continue;
                    if (action == FileConflictAction.KeepBoth)
                    {
                        dst = GetUniqueDestinationPath(destFolder, name);
                    }
                    else if (action == FileConflictAction.Overwrite)
                    {
                        overwrite = true;
                    }
                }

                if (isFile)
                {
                    if (isMove) File.Move(src, dst, overwrite);
                    else File.Copy(src, dst, overwrite);
                    undoEntries.Add(new FileUndoEntry(src, dst, false));
                }
                else
                {
                    if (overwrite && Directory.Exists(dst))
                    {
                        CopyDirectory(src, dst);
                        if (isMove) Directory.Delete(src, recursive: true);
                    }
                    else if (isMove)
                    {
                        Directory.Move(src, dst);
                    }
                    else
                    {
                        CopyDirectory(src, dst);
                    }
                    undoEntries.Add(new FileUndoEntry(src, dst, true));
                }
            }
            catch { }
        }
    }

    private void BtnDeleteFiles_Click(object sender, RoutedEventArgs e) => DeleteSelectedFiles(permanent: false);

    private void DeleteSelectedFiles(bool permanent)
    {
        if (_selectedItems.Count == 0) return;
        string summary = _selectedItems.Count == 1
            ? _selectedItems[0].DisplayName
            : $"{_selectedItems[0].DisplayName} 외 {_selectedItems.Count - 1}개 항목 (총 {_selectedItems.Count}개)";

        string? note = permanent
            ? "⚠️ 휴지통을 거치지 않고 즉시 영구 삭제되며 복구할 수 없습니다!"
            : (_enableFileUndo
                ? "💡 휴지통(및 Ctrl+Z 복구)으로 이동되어 언제든 되돌릴 수 있어요. (영구 삭제: Alt+Del)"
                : "💡 Windows 휴지통으로 이동되어 언제든 복구할 수 있어요. (영구 삭제: Alt+Del)");

        if (!SiamDialog.ConfirmDelete(this, summary, permanent, note))
            return;

        var undoEntries = new List<FileUndoEntry>();
        foreach (var item in _selectedItems.ToList())
        {
            try
            {
                if (permanent)
                {
                    if (item.IsFolder && Directory.Exists(item.FullPath))
                        Directory.Delete(item.FullPath, recursive: true);
                    else if (File.Exists(item.FullPath))
                        File.Delete(item.FullPath);
                }
                else if (_enableFileUndo)
                {
                    string batchDir = Path.Combine(UndoTrashRoot, Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(batchDir);
                    string backup = Path.Combine(batchDir, Path.GetFileName(item.FullPath));
                    if (item.IsFolder && Directory.Exists(item.FullPath))
                    {
                        Directory.Move(item.FullPath, backup);
                        undoEntries.Add(new FileUndoEntry(item.FullPath, backup, true));
                    }
                    else if (File.Exists(item.FullPath))
                    {
                        File.Move(item.FullPath, backup);
                        undoEntries.Add(new FileUndoEntry(item.FullPath, backup, false));
                    }
                }
                else
                {
                    if (!SiamDialog.SendToRecycleBin(item.FullPath))
                        SiamDialog.ShowInfo(this, "삭제 오류", $"휴지통 이동 실패: {item.DisplayName}", SiamDialogMood.Warning);
                }
            }
            catch (Exception ex)
            {
                SiamDialog.ShowInfo(this, "삭제 오류", $"삭제 실패: {ex.Message}", SiamDialogMood.Warning);
            }
        }
        if (undoEntries.Count > 0) RecordFileUndo(FileUndoKind.Delete, undoEntries);
        NavigateTo(_currentFolder, recordHistory: false);
        TxtStatusRight.Text = permanent ? "영구 삭제 완료 🔥" : "휴지통으로 이동 완료 🗑️";
    }

    private void BtnRenameFile_Click(object sender, RoutedEventArgs e)
    {
        var item = _selectedItems.FirstOrDefault();
        if (item == null || item.IsParent) return;

        string? newName = SiamDialog.ShowRename(this, item.DisplayName);
        if (string.IsNullOrWhiteSpace(newName) || newName == item.DisplayName) return;

        try
        {
            string dir = Path.GetDirectoryName(item.FullPath) ?? _currentFolder;
            string dst = Path.Combine(dir, newName.Trim());
            if (item.IsFolder) Directory.Move(item.FullPath, dst);
            else File.Move(item.FullPath, dst);
            RecordFileUndo(FileUndoKind.Rename, new List<FileUndoEntry> { new(item.FullPath, dst, item.IsFolder) });
            NavigateTo(_currentFolder, recordHistory: false);
        }
        catch (Exception ex)
        {
            SiamDialog.ShowInfo(this, "이름 변경 오류", $"이름 변경 실패: {ex.Message}", SiamDialogMood.Warning);
        }
    }

    private string? ShowRenameDialog(string currentName)
    {
        var dlg = new Window
        {
            Title = "이름 변경",
            Width = 380,
            Height = 148,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = (Brush)Application.Current.Resources["BgPrimaryBrush"],
            Foreground = (Brush)Application.Current.Resources["TextPrimaryBrush"]
        };

        var panel = new StackPanel { Margin = new Thickness(16) };
        var tb = new TextBox { Text = currentName, FontSize = 13, Padding = new Thickness(6, 5, 6, 5), Margin = new Thickness(0, 0, 0, 12) };
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = "변경", Width = 74, Margin = new Thickness(0, 0, 6, 0), IsDefault = true, Style = (Style)Application.Current.Resources["SiamPrimaryButtonStyle"] };
        var cancel = new Button { Content = "취소", Width = 74, IsCancel = true, Style = (Style)Application.Current.Resources["SiamButtonStyle"] };

        ok.Click += (_, _) => { dlg.DialogResult = true; dlg.Close(); };
        btnRow.Children.Add(ok);
        btnRow.Children.Add(cancel);
        panel.Children.Add(tb);
        panel.Children.Add(btnRow);
        dlg.Content = panel;
        dlg.Loaded += (_, _) =>
        {
            tb.Focus();
            int dot = currentName.LastIndexOf('.');
            tb.Select(0, dot > 0 ? dot : currentName.Length);
        };

        return dlg.ShowDialog() == true ? tb.Text : null;
    }

    private static string GetUniqueDestinationPath(string folder, string name)
    {
        string dst = Path.Combine(folder, name);
        if (!File.Exists(dst) && !Directory.Exists(dst)) return dst;
        string stem = Path.GetFileNameWithoutExtension(name);
        string ext = Path.GetExtension(name);
        int i = 1;
        while (File.Exists(dst) || Directory.Exists(dst))
            dst = Path.Combine(folder, $"{stem} ({i++}){ext}");
        return dst;
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.EnumerateFiles(src))
            File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), overwrite: true);
        foreach (var sub in Directory.EnumerateDirectories(src))
            CopyDirectory(sub, Path.Combine(dst, Path.GetFileName(sub)));
    }

    // ==================== RIBBON & NAV BUTTONS ====================

    private void BtnViewLarge_Click(object sender, RoutedEventArgs e)
    {
        var selImg = _selectedItems.FirstOrDefault(x => x.IsImage) ?? _imageItemsOnly.FirstOrDefault();
        if (selImg != null)
        {
            int idx = _imageItemsOnly.IndexOf(selImg);
            if (idx >= 0) EnterViewerMode(idx);
        }
    }

    private void BtnSlideshow_Click(object sender, RoutedEventArgs e) => BtnViewLarge_Click(sender, e);

    private void BtnViewMode_Click(object sender, RoutedEventArgs e)
    {
        if (BtnViewMode.ContextMenu != null)
        {
            VmTogglePreviewPane.IsChecked = TogglePreviewPane.IsChecked == true;
            BtnViewMode.ContextMenu.PlacementTarget = BtnViewMode;
            BtnViewMode.ContextMenu.IsOpen = true;
        }
    }

    private void ViewMode_Select(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi || mi.Tag is not string mode) return;
        ApplyViewDisplayMode(mode);
    }

    private void VmTogglePreviewPane_Click(object sender, RoutedEventArgs e)
    {
        TogglePreviewPane.IsChecked = VmTogglePreviewPane.IsChecked;
    }

    private void ApplyViewDisplayMode(string mode)
    {
        _viewDisplayMode = mode;
        foreach (var m in new[] { VmPreview, VmLarge, VmIcon, VmCompact, VmDetails, VmFilmstrip })
            m.IsChecked = (m.Tag as string) == mode;

        ThumbListBox.Visibility = Visibility.Collapsed;
        CompactListBox.Visibility = Visibility.Collapsed;
        DetailsListView.Visibility = Visibility.Collapsed;
        FilmstripGrid.Visibility = Visibility.Collapsed;

        switch (mode)
        {
            case "large":
                ThumbListBox.Visibility = Visibility.Visible;
                CardWidth = 228;
                SliderThumbSize.Value = 228;
                TxtViewModeLabel.Text = "큰 아이콘";
                RebuildVirtualizedRows();
                break;
            case "icon":
                ThumbListBox.Visibility = Visibility.Visible;
                CardWidth = 116;
                SliderThumbSize.Value = 116;
                TxtViewModeLabel.Text = "아이콘";
                RebuildVirtualizedRows();
                break;
            case "compact":
                CompactListBox.Visibility = Visibility.Visible;
                TxtViewModeLabel.Text = "간단히";
                break;
            case "details":
                DetailsListView.Visibility = Visibility.Visible;
                TxtViewModeLabel.Text = "자세히";
                break;
            case "filmstrip":
                FilmstripGrid.Visibility = Visibility.Visible;
                TxtViewModeLabel.Text = "필름형식";
                UpdateSidePreview(_selectedItems.LastOrDefault() ?? _imageItemsOnly.FirstOrDefault());
                break;
            default:
                ThumbListBox.Visibility = Visibility.Visible;
                CardWidth = 168;
                SliderThumbSize.Value = 168;
                TxtViewModeLabel.Text = "미리보기";
                RebuildVirtualizedRows();
                break;
        }
    }

    private void AltList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox lb)
        {
            foreach (var it in _selectedItems) it.IsSelected = false;
            _selectedItems.Clear();
            foreach (var obj in lb.SelectedItems)
            {
                if (obj is ExplorerItem item)
                {
                    item.IsSelected = true;
                    _selectedItems.Add(item);
                }
            }
            UpdateStatusBar();
        }
    }

    private void AltList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is System.Windows.Controls.Primitives.Selector sel && sel.SelectedItem is ExplorerItem item)
            OpenExplorerItem(item);
    }

    private void BtnSortCycle_Click(object sender, RoutedEventArgs e)
    {
        if (BtnSortCycle.ContextMenu != null)
        {
            UpdateSortMenuUI();
            BtnSortCycle.ContextMenu.PlacementTarget = BtnSortCycle;
            BtnSortCycle.ContextMenu.IsOpen = true;
        }
    }

    private void SortMode_Select(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && int.TryParse(mi.Tag as string, out int mode))
        {
            _sortMode = mode;
            // Sensible default direction when switching to Date or Size (newest / largest first)
            if (mode is 1 or 2) _sortDescending = true;
            else if (mode is 0 or 4) _sortDescending = false;
            UpdateSortMenuUI();
            ApplyFilterAndRebuildRows();
        }
    }

    private void SortDir_Select(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string dir)
        {
            _sortDescending = dir == "desc";
            UpdateSortMenuUI();
            ApplyFilterAndRebuildRows();
        }
    }

    private void DetailsColumnHeader_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is GridViewColumnHeader header && header.Tag is string tag && int.TryParse(tag, out int mode))
        {
            if (_sortMode == mode)
                _sortDescending = !_sortDescending;
            else
            {
                _sortMode = mode;
                _sortDescending = mode is 1 or 2;
            }
            UpdateSortMenuUI();
            ApplyFilterAndRebuildRows();
        }
    }

    private void DetailsRow_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ExplorerItem item } && item.IsOtherFile)
            item.EnsureThumbnailLoaded(_thumbService, 64);
    }

    private void UpdateSortMenuUI()
    {
        if (SortName == null) return;
        SortName.IsChecked = _sortMode == 0;
        SortDate.IsChecked = _sortMode == 1;
        SortSize.IsChecked = _sortMode == 2;
        SortPsd.IsChecked = _sortMode == 3;
        SortType.IsChecked = _sortMode == 4;
        SortAsc.IsChecked = !_sortDescending;
        SortDesc.IsChecked = _sortDescending;

        string arrow = _sortDescending ? "▼" : "▲";
        string name = _sortMode switch
        {
            1 => "날짜",
            2 => "크기",
            3 => "PSD",
            4 => "유형",
            _ => "이름"
        };
        TxtSortLabel.Text = $"{name} {arrow}";
    }

    private void BtnLaunchCapture_Click(object sender, RoutedEventArgs e)
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        {
            Path.Combine(baseDir, "SiamCapture.exe"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "SiamCapture", "bin", "Release", "net8.0-windows", "SiamCapture.exe")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "SiamCapture", "bin", "Debug", "net8.0-windows", "SiamCapture.exe"))
        };
        string? exe = candidates.FirstOrDefault(File.Exists);
        if (exe != null)
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
        else
            MessageBox.Show("SiamCapture.exe를 찾을 수 없습니다.", "샴캡쳐", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnBack_Click(object sender, RoutedEventArgs e)
    {
        if (_backStack.Count == 0) return;
        _forwardStack.Push(CurrentLocationToken);
        NavigateByToken(_backStack.Pop(), recordHistory: false);
    }

    private void BtnForward_Click(object sender, RoutedEventArgs e)
    {
        if (_forwardStack.Count == 0) return;
        _backStack.Push(CurrentLocationToken);
        NavigateByToken(_forwardStack.Pop(), recordHistory: false);
    }

    private void BtnUp_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_currentZipPath))
        {
            if (!string.IsNullOrEmpty(_currentZipSubPath))
            {
                NavigateToZip(_currentZipPath, ZipImageHelper.GetParentSubPath(_currentZipSubPath), recordHistory: true);
            }
            else
            {
                string? dir = Path.GetDirectoryName(_currentZipPath);
                if (!string.IsNullOrEmpty(dir)) NavigateTo(dir, recordHistory: true);
            }
            return;
        }
        var parent = Directory.GetParent(_currentFolder);
        if (parent != null) NavigateTo(parent.FullName, recordHistory: true);
    }

    private void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_currentZipPath))
            NavigateToZip(_currentZipPath, _currentZipSubPath, recordHistory: false);
        else if (!string.IsNullOrEmpty(_currentFolder))
            NavigateTo(_currentFolder, recordHistory: false);
    }

    private void BtnQuickDesktop_Click(object sender, RoutedEventArgs e) =>
        NavigateTo(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), recordHistory: true);

    private void BtnQuickPictures_Click(object sender, RoutedEventArgs e) =>
        NavigateTo(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), recordHistory: true);

    private void BtnQuickDownloads_Click(object sender, RoutedEventArgs e) =>
        NavigateTo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"), recordHistory: true);

    private void BtnOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "폴더 선택" };
        if (Directory.Exists(_currentFolder)) dlg.InitialDirectory = _currentFolder;
        if (dlg.ShowDialog() == true) NavigateTo(dlg.FolderName, recordHistory: true);
    }

    private void TxtFolderPath_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OpenPath(TxtFolderPath.Text.Trim());
    }

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilterAndRebuildRows();
    private void Filter_Changed(object sender, RoutedEventArgs e) { if (IsLoaded) ApplyFilterAndRebuildRows(); }

    private void ThumbListBox_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!IsLoaded || _visibleItems.Count == 0) return;
        double availWidth = Math.Max(300, ThumbListBox.ActualWidth - 36);
        int cols = Math.Max(1, (int)(availWidth / (CardWidth + 12)));
        if (cols != _lastGridCols)
            RebuildVirtualizedRows();
    }

    private void BtnTheme_Click(object sender, RoutedEventArgs e)
    {
        bool nextDark = !ThemeManager.IsDark;
        ThemeManager.ApplyTheme(Application.Current.Resources, nextDark);
        TxtThemeIcon.Text = nextDark ? "☀️" : "🌙";
        TxtThemeLabel.Text = nextDark ? "크림모드" : "다크모드";
    }

    private void BtnClearCache_Click(object sender, RoutedEventArgs e)
    {
        _thumbService.ClearDiskCache();
        TxtStatusRight.Text = "썸네일 캐시를 비웠습니다 🧹";
    }

    private void CtxOpen_Click(object sender, RoutedEventArgs e)
    {
        var first = _selectedItems.FirstOrDefault();
        if (first != null) OpenExplorerItem(first);
    }

    private void CtxOpenExternal_Click(object sender, RoutedEventArgs e)
    {
        var first = _selectedItems.FirstOrDefault();
        if (first != null && File.Exists(first.FullPath))
        {
            try { Process.Start(new ProcessStartInfo(first.FullPath) { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show($"열기 실패: {ex.Message}", "오류"); }
        }
    }

    private void CtxRevealExplorer_Click(object sender, RoutedEventArgs e)
    {
        var first = _selectedItems.FirstOrDefault();
        if (first != null)
            Process.Start("explorer.exe", $"/select,\"{first.FullPath}\"");
    }

    private async void CtxCopyPixels_Click(object sender, RoutedEventArgs e)
    {
        var first = _selectedItems.FirstOrDefault(x => x.IsImage);
        if (first != null && await ImageToolsHelper.CopyPixelsToClipboardAsync(first))
            TxtStatusRight.Text = $"'{first.DisplayName}' 이미지를 클립보드에 복사했습니다 📋";
    }

    private async void CtxDecorate_Click(object sender, RoutedEventArgs e)
    {
        var targets = _selectedItems.Where(x => x.IsImage && !x.IsZipEntry).ToList();
        if (targets.Count == 0)
            targets = _visibleItems.Where(x => x.IsImage && !x.IsZipEntry).ToList();
        if (targets.Count == 0)
        {
            SiamDialog.ShowInfo(this, "샴씨 꾸미기", "꾸밀 이미지를 먼저 선택해주세요! 🐾", SiamDialogMood.Info);
            return;
        }
        int n = await ImageToolsHelper.ShowDecorateDialogAsync(this, targets);
        if (n > 0)
        {
            NavigateTo(_currentFolder, recordHistory: false);
            TxtStatusRight.Text = $"{n}개 이미지 꾸미기 저장 완료 ✨";
        }
    }

    private async void CtxBatchEdit_Click(object sender, RoutedEventArgs e)
    {
        var targets = _selectedItems.Where(x => x.IsImage && !x.IsZipEntry).ToList();
        if (targets.Count == 0)
            targets = _visibleItems.Where(x => x.IsImage && !x.IsZipEntry).ToList();
        if (targets.Count == 0)
        {
            SiamDialog.ShowInfo(this, "이미지 일괄편집", "일괄편집할 이미지를 먼저 선택해주세요! 🐾", SiamDialogMood.Info);
            return;
        }
        int n = await ImageToolsHelper.ShowBatchEditDialogAsync(this, targets);
        if (n > 0)
        {
            NavigateTo(_currentFolder, recordHistory: false);
            TxtStatusRight.Text = $"{n}개 이미지 일괄편집 완료 🎨";
        }
    }

    private async void CtxRotate_Click(object sender, RoutedEventArgs e)
    {
        int n = await ImageToolsHelper.ShowRotateDialogAsync(this, _selectedItems);
        if (n > 0)
        {
            NavigateTo(_currentFolder, recordHistory: false);
            TxtStatusRight.Text = $"{n}개 이미지 회전 저장 완료 ↻";
        }
    }

    private async void CtxResize_Click(object sender, RoutedEventArgs e)
    {
        int n = await ImageToolsHelper.ShowResizeDialogAsync(this, _selectedItems);
        if (n > 0)
        {
            NavigateTo(_currentFolder, recordHistory: false);
            TxtStatusRight.Text = $"{n}개 이미지 크기변경 완료 📐";
        }
    }

    private async void CtxConvert_Click(object sender, RoutedEventArgs e)
    {
        int n = await ImageToolsHelper.ShowConvertDialogAsync(this, _selectedItems);
        if (n > 0)
        {
            NavigateTo(_currentFolder, recordHistory: false);
            TxtStatusRight.Text = $"{n}개 이미지 포맷변환 완료 🔄";
        }
    }

    private async void CtxPrint_Click(object sender, RoutedEventArgs e)
    {
        var first = _selectedItems.FirstOrDefault(x => x.IsImage);
        if (first != null) await ImageToolsHelper.PrintImageAsync(first);
    }

    private void CtxProperties_Click(object sender, RoutedEventArgs e)
    {
        var first = _selectedItems.FirstOrDefault();
        if (first != null) ImageToolsHelper.ShowPropertiesDialog(this, first);
    }

    private string? ResolveArchiverExe()
    {
        if (!string.IsNullOrWhiteSpace(_archiverExePath) && File.Exists(_archiverExePath))
            return _archiverExePath;

        string[] candidates =
        {
            @"C:\Program Files\Bandizip\Bandizip.exe",
            @"C:\Program Files (x86)\Bandizip\Bandizip.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Bandizip\Bandizip.exe"),
            @"C:\Program Files\7-Zip\7zG.exe",
            @"C:\Program Files (x86)\7-Zip\7zG.exe",
            @"C:\Program Files\ESTsoft\ALZip\ALZip.exe",
            @"C:\Program Files (x86)\ESTsoft\ALZip\ALZip.exe",
            @"C:\Program Files\WinRAR\WinRAR.exe"
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private string GetArchiverDisplayName()
    {
        string? exe = ResolveArchiverExe();
        if (exe == null) return "기본 압축 프로그램";
        string fn = Path.GetFileNameWithoutExtension(exe).ToLowerInvariant();
        if (fn.Contains("bandizip") || fn == "bz") return "반디집";
        if (fn.StartsWith("7z")) return "7-Zip";
        if (fn.Contains("alzip")) return "알집";
        if (fn.Contains("winrar")) return "WinRAR";
        return Path.GetFileNameWithoutExtension(exe);
    }

    private void CtxRegisterArchiver_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "사용할 압축 프로그램 실행 파일(.exe)을 선택하세요 (예: Bandizip.exe, 7zG.exe)",
            Filter = "실행 파일 (*.exe)|*.exe"
        };
        string? cur = ResolveArchiverExe();
        if (cur != null) dlg.InitialDirectory = Path.GetDirectoryName(cur);

        if (dlg.ShowDialog() == true && File.Exists(dlg.FileName))
        {
            _archiverExePath = dlg.FileName;
            SaveSettings();
            TxtStatusRight.Text = $"압축 프로그램 등록 완료: {GetArchiverDisplayName()} ⚙️";
        }
    }

    private async Task RunExternalArchiverAsync(string mode)
    {
        var zips = _selectedItems.Where(x => x.IsZip).ToList();
        if (zips.Count == 0) return;

        string? exe = ResolveArchiverExe();
        if (exe == null)
        {
            // No archiver detected -> open with Windows default shell handler
            foreach (var z in zips)
                try { Process.Start(new ProcessStartInfo(z.FullPath) { UseShellExecute = true }); } catch { }
            return;
        }

        string exeName = Path.GetFileNameWithoutExtension(exe).ToLowerInvariant();
        bool isBandizip = exeName.Contains("bandizip") || exeName == "bz";
        bool is7z = exeName.StartsWith("7z");

        foreach (var z in zips)
        {
            string parentDir = Path.GetDirectoryName(z.FullPath) ?? _currentFolder;
            string folderDest = Path.Combine(parentDir, Path.GetFileNameWithoutExtension(z.FullPath));
            string args;

            if (mode == "open")
            {
                args = $"\"{z.FullPath}\"";
            }
            else if (isBandizip)
            {
                args = mode switch
                {
                    "auto" => $"x -target:auto -o:\"{parentDir}\" \"{z.FullPath}\"",
                    "folder" => $"x -target:name -o:\"{parentDir}\" \"{z.FullPath}\"",
                    "jp" => $"x -cp:932 -target:auto -o:\"{parentDir}\" \"{z.FullPath}\"",
                    _ => $"x -o:\"{parentDir}\" \"{z.FullPath}\""
                };
            }
            else if (is7z)
            {
                string dest = mode == "here" ? parentDir : folderDest;
                args = $"x \"{z.FullPath}\" -o\"{dest}\"";
            }
            else
            {
                args = $"\"{z.FullPath}\"";
            }

            try
            {
                var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false };
                var proc = Process.Start(psi);
                if (proc != null && mode != "open")
                {
                    TxtStatusRight.Text = $"{GetArchiverDisplayName()}으로 압축 푸는 중... ⚡";
                    await proc.WaitForExitAsync();
                }
            }
            catch
            {
                try { Process.Start(new ProcessStartInfo(z.FullPath) { UseShellExecute = true }); } catch { }
            }
        }

        if (mode != "open")
        {
            NavigateTo(_currentFolder, recordHistory: false);
            TxtStatusRight.Text = $"{GetArchiverDisplayName()} 압축 풀기 완료! ⚡";
        }
    }

    private async void CtxArchiverExtractHere_Click(object sender, RoutedEventArgs e) => await RunExternalArchiverAsync("here");
    private async void CtxArchiverExtractAuto_Click(object sender, RoutedEventArgs e) => await RunExternalArchiverAsync("auto");
    private async void CtxArchiverExtractFolder_Click(object sender, RoutedEventArgs e) => await RunExternalArchiverAsync("folder");
    private async void CtxArchiverExtractJapanese_Click(object sender, RoutedEventArgs e) => await RunExternalArchiverAsync("jp");
    private async void CtxArchiverOpen_Click(object sender, RoutedEventArgs e) => await RunExternalArchiverAsync("open");

    private async void CtxExtractToSubfolder_Click(object sender, RoutedEventArgs e)
    {
        // Case 1: Selected .zip file(s) in normal folder
        var zips = _selectedItems.Where(x => x.IsZip).ToList();
        if (zips.Count > 0)
        {
            TxtStatusRight.Text = "압축 푸는 중...";
            int totalFiles = 0;
            await Task.Run(() =>
            {
                foreach (var z in zips)
                {
                    string parent = Path.GetDirectoryName(z.FullPath) ?? _currentFolder;
                    string dest = Path.Combine(parent, Path.GetFileNameWithoutExtension(z.FullPath));
                    totalFiles += ZipImageHelper.ExtractAllToDirectory(z.FullPath, dest);
                }
            });
            NavigateTo(_currentFolder, recordHistory: false);
            TxtStatusRight.Text = $"압축 풀기 완료 ({totalFiles}개 파일) 📦";
            return;
        }

        // Case 2: Currently browsing inside a .zip -> extract entire ZIP into subfolder next to the ZIP
        var zipEntry = _selectedItems.FirstOrDefault(x => x.IsZipEntry);
        if (zipEntry?.ZipPath != null)
        {
            string zipPath = zipEntry.ZipPath;
            string parent = Path.GetDirectoryName(zipPath)!;
            string dest = Path.Combine(parent, Path.GetFileNameWithoutExtension(zipPath));
            TxtStatusRight.Text = "ZIP 전체 압축 푸는 중...";
            int count = await Task.Run(() => ZipImageHelper.ExtractAllToDirectory(zipPath, dest));
            NavigateTo(dest, recordHistory: true);
            TxtStatusRight.Text = $"압축 풀기 완료 ({count}개 파일) 📦";
        }
    }

    private async void CtxExtractHere_Click(object sender, RoutedEventArgs e)
    {
        // Case 1: Selected .zip file(s) -> extract right into current folder
        var zips = _selectedItems.Where(x => x.IsZip).ToList();
        if (zips.Count > 0)
        {
            TxtStatusRight.Text = "여기에 압축 푸는 중...";
            int totalFiles = 0;
            await Task.Run(() =>
            {
                foreach (var z in zips)
                {
                    string parent = Path.GetDirectoryName(z.FullPath) ?? _currentFolder;
                    totalFiles += ZipImageHelper.ExtractAllToDirectory(z.FullPath, parent);
                }
            });
            NavigateTo(_currentFolder, recordHistory: false);
            TxtStatusRight.Text = $"여기에 압축 풀기 완료 ({totalFiles}개 파일) 📂";
            return;
        }

        // Case 2: Selected PSD/image entries inside a .zip -> extract ONLY selected files into ZIP's folder
        var entries = _selectedItems.Where(x => x.IsZipEntry && x.ZipPath != null && x.ZipEntryName != null).ToList();
        if (entries.Count > 0)
        {
            string zipPath = entries[0].ZipPath!;
            string dest = Path.GetDirectoryName(zipPath)!;
            var names = entries.Select(x => x.ZipEntryName!).ToList();
            TxtStatusRight.Text = "선택한 파일 추출 중...";
            int count = await Task.Run(() => ZipImageHelper.ExtractEntriesToDirectory(zipPath, names, dest));
            TxtStatusRight.Text = $"선택한 {count}개 파일을 '{Path.GetFileName(dest)}' 폴더에 추출했습니다 📤";
        }
    }

    // ==================== FULL VIEWER MODE ====================

    private async void EnterViewerMode(int index)
    {
        if (index < 0 || index >= _imageItemsOnly.Count) return;
        _isViewerMode = true;
        ExplorerGrid.Visibility = Visibility.Collapsed;
        ExplorerRibbon.Visibility = Visibility.Collapsed;
        AddressBarBorder.Visibility = Visibility.Collapsed;
        AddressBarRow.Height = new GridLength(0);
        ViewerGrid.Visibility = Visibility.Visible;
        ViewerRibbon.Visibility = Visibility.Visible;
        await ShowViewerItemAsync(index);
    }

    private void ExitViewerMode()
    {
        var lastViewed = CurrentViewerItem;
        StopSlideshow();
        _isViewerMode = false;
        _viewerCts?.Cancel();
        ViewerGrid.Visibility = Visibility.Collapsed;
        ViewerRibbon.Visibility = Visibility.Collapsed;
        AddressBarBorder.Visibility = Visibility.Visible;
        AddressBarRow.Height = new GridLength(40);
        ExplorerGrid.Visibility = Visibility.Visible;
        ExplorerRibbon.Visibility = Visibility.Visible;
        ViewerImage.Source = null;
        Title = "샴씨 (SiamSee) — 초고속 PSD & 이미지 탐색기";

        // Sync selection & scroll position in the grid to the LAST viewed image!
        if (lastViewed != null && _visibleItems.Contains(lastViewed))
        {
            foreach (var s in _selectedItems) s.IsSelected = false;
            _selectedItems.Clear();
            lastViewed.IsSelected = true;
            _selectedItems.Add(lastViewed);
            _lastSelectedAnchor = lastViewed;

            if (ThumbListBox.ItemsSource is List<ThumbnailRow> rows)
            {
                var targetRow = rows.FirstOrDefault(r => r.Items.Contains(lastViewed));
                if (targetRow != null)
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        ThumbListBox.ScrollIntoView(targetRow);
                    }, DispatcherPriority.Loaded);
                }
            }
        }

        UpdateStatusBar();
    }

    private async Task ShowViewerItemAsync(int index)
    {
        if (index < 0 || index >= _imageItemsOnly.Count) return;
        _viewerCts?.Cancel();
        var cts = new CancellationTokenSource();
        _viewerCts = cts;

        var item = _imageItemsOnly[index];
        _currentViewerIndex = index;
        _rotation = 0;
        _flipH = false;
        _minimapDismissed = false;
        ClearViewerSelection();
        ResetViewTransform();

        TxtInfoIndex.Text = $"{index + 1} / {_imageItemsOnly.Count}";
        TxtInfoName.Text = item.DisplayName;
        TxtInfoSize.Text = item.SizeText;
        TxtInfoDate.Text = item.LastWriteTime.ToString("yyyy-MM-dd HH:mm");
        TxtInfoFormat.Text = item.BadgeText;
        TxtInfoRes.Text = string.IsNullOrEmpty(item.DimensionsText) ? "읽는 중..." : item.DimensionsText;
        Title = $"{item.DisplayName} — 샴씨 (SiamSee)";

        if (_prefetchCache.TryGetValue(item.FullPath, out var prefetched))
        {
            ViewerImage.Source = prefetched;
            ViewerLoadingBadge.Visibility = Visibility.Collapsed;
            FitImageToViewport(prefetched);
            UpdateFullMetadata(item, prefetched);
            PrefetchNeighbors(index);
            return;
        }

        if (item.Thumbnail != null)
        {
            ViewerImage.Source = item.Thumbnail;
            FitImageToViewport(item.Thumbnail);
        }

        ViewerLoadingBadge.Visibility = Visibility.Visible;
        var sw = Stopwatch.StartNew();
        BitmapSource? full = null;
        try
        {
            full = item.IsZipEntry && item.ZipPath != null && item.ZipEntryName != null
                ? await Task.Run(() => ZipImageHelper.LoadFullImage(item.ZipPath, item.ZipEntryName), cts.Token)
                : await ThumbnailService.LoadFullImageAsync(item.FullPath, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            full = null;
        }
        sw.Stop();

        if (cts.IsCancellationRequested || !_isViewerMode) return;
        ViewerLoadingBadge.Visibility = Visibility.Collapsed;

        if (full != null)
        {
            ViewerImage.Source = full;
            FitImageToViewport(full);
            UpdateFullMetadata(item, full);
            TxtStatusRight.Text = $"원본 로드 {sw.ElapsedMilliseconds}ms";
            if (_prefetchCache.Count >= 4) _prefetchCache.Clear();
            _prefetchCache[item.FullPath] = full;
        }
        PrefetchNeighbors(index);
    }

    private void UpdateFullMetadata(ExplorerItem item, BitmapSource bmp)
    {
        TxtInfoRes.Text = $"{bmp.PixelWidth} × {bmp.PixelHeight} px";
        TxtStatusRes.Text = $"{bmp.PixelWidth} × {bmp.PixelHeight}";
        if (item.IsPsd)
        {
            var meta = PsdFastReader.ReadMetadata(item.FullPath);
            if (meta != null)
                TxtInfoFormat.Text = $"{(meta.IsPsb ? "PSB" : "PSD")} · {meta.ColorModeName} {meta.Depth}bit ({meta.Channels}ch)";
        }
    }

    private void PrefetchNeighbors(int index)
    {
        _prefetchCts?.Cancel();
        var pCts = new CancellationTokenSource();
        _prefetchCts = pCts;
        var token = pCts.Token;

        var neighbors = new List<ExplorerItem>(2);
        foreach (int ni in new[] { index + 1, index - 1 })
        {
            if (ni >= 0 && ni < _imageItemsOnly.Count && !_prefetchCache.ContainsKey(_imageItemsOnly[ni].FullPath))
                neighbors.Add(_imageItemsOnly[ni]);
        }
        if (neighbors.Count == 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                // Small delay so rapid wheel scrolling doesn't decode skipped images
                await Task.Delay(120, token).ConfigureAwait(false);
                await _prefetchGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    foreach (var neighbor in neighbors)
                    {
                        if (token.IsCancellationRequested) break;
                        string p = neighbor.FullPath;
                        var bmp = neighbor.IsZipEntry && neighbor.ZipPath != null && neighbor.ZipEntryName != null
                            ? ZipImageHelper.LoadFullImage(neighbor.ZipPath, neighbor.ZipEntryName)
                            : await ThumbnailService.LoadFullImageAsync(p, token).ConfigureAwait(false);
                        if (bmp != null && !token.IsCancellationRequested)
                        {
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                if (_prefetchCache.Count >= 4) _prefetchCache.Clear();
                                _prefetchCache[p] = bmp;
                            });
                        }
                    }
                }
                finally
                {
                    _prefetchGate.Release();
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        });
    }

    private void FitImageToViewport(BitmapSource bmp)
    {
        _autoFitMode = true;
        ImgTranslate.X = 0;
        ImgTranslate.Y = 0;

        ViewerImage.Width = bmp.PixelWidth;
        ViewerImage.Height = bmp.PixelHeight;

        if (ViewerCanvasHost.ActualWidth < 10 || ViewerCanvasHost.ActualHeight < 10)
            ViewerCanvasHost.UpdateLayout();

        double vw = Math.Max(200, ViewerCanvasHost.ActualWidth);
        double vh = Math.Max(200, ViewerCanvasHost.ActualHeight);

        Canvas.SetLeft(ViewerImage, (vw - bmp.PixelWidth) / 2.0);
        Canvas.SetTop(ViewerImage, (vh - bmp.PixelHeight) / 2.0);

        bool rotated90 = Math.Abs(_rotation % 180) == 90;
        double imgW = rotated90 ? bmp.PixelHeight : bmp.PixelWidth;
        double imgH = rotated90 ? bmp.PixelWidth : bmp.PixelHeight;

        double scale = Math.Min((vw - 24) / imgW, (vh - 24) / imgH);
        // Large images fit screen cleanly; small images display at crisp 1:1 original size!
        _zoom = Math.Min(1.0, scale);
        ApplyTransform();
    }

    private void CenterImageAtOriginalSize()
    {
        _autoFitMode = false;
        ImgTranslate.X = 0;
        ImgTranslate.Y = 0;
        if (ViewerImage.Source is BitmapSource bmp)
        {
            ViewerImage.Width = bmp.PixelWidth;
            ViewerImage.Height = bmp.PixelHeight;
            double vw = Math.Max(200, ViewerCanvasHost.ActualWidth);
            double vh = Math.Max(200, ViewerCanvasHost.ActualHeight);
            Canvas.SetLeft(ViewerImage, (vw - bmp.PixelWidth) / 2.0);
            Canvas.SetTop(ViewerImage, (vh - bmp.PixelHeight) / 2.0);
        }
        _zoom = 1.0;
        ApplyTransform();
    }

    private void ResetViewTransform()
    {
        ImgTranslate.X = 0;
        ImgTranslate.Y = 0;
        _zoom = 1.0;
        ApplyTransform();
    }

    private void ViewerCanvasHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isViewerMode || ViewerImage.Source is not BitmapSource bmp) return;
        if (_autoFitMode)
        {
            FitImageToViewport(bmp);
        }
        else
        {
            Canvas.SetLeft(ViewerImage, (ViewerCanvasHost.ActualWidth - bmp.PixelWidth) / 2.0);
            Canvas.SetTop(ViewerImage, (ViewerCanvasHost.ActualHeight - bmp.PixelHeight) / 2.0);
        }
    }

    private void ApplyTransform()
    {
        ImgScale.ScaleX = _flipH ? -_zoom : _zoom;
        ImgScale.ScaleY = _zoom;
        ImgRotate.Angle = _rotation;
        UpdateMinimap();
        if (_isViewerMode && _currentViewerIndex >= 0 && _currentViewerIndex < _imageItemsOnly.Count)
        {
            var cur = _imageItemsOnly[_currentViewerIndex];
            TxtStatusSel.Text = $"{_currentViewerIndex + 1} / {_imageItemsOnly.Count}";
            TxtStatusTotal.Text = $"{cur.DisplayName} ({cur.SizeText})";
            TxtStatusRight.Text = $"배율 {Math.Round(_zoom * 100)}% · 좌클릭: 확대 · 드래그: 영역선택 · 우드래그: 이동";
        }
    }

    private void BtnFullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void BtnViewerSlideshow_Click(object sender, RoutedEventArgs e)
    {
        if (_slideshowTimer != null && _slideshowTimer.IsEnabled)
        {
            StopSlideshow();
            return;
        }
        _slideshowTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _slideshowTimer.Tick -= SlideshowTimer_Tick;
        _slideshowTimer.Tick += SlideshowTimer_Tick;
        _slideshowTimer.Start();
        TxtSlideIcon.Text = "⏸️";
        TxtSlideLabel.Text = "정지";
        TxtStatusRight.Text = "연속보기 재생 중 (2.5초 간격) ▶️";
    }

    private void SlideshowTimer_Tick(object? sender, EventArgs e) => BtnNext_Click(this, new RoutedEventArgs());

    private void StopSlideshow()
    {
        if (_slideshowTimer != null) _slideshowTimer.Stop();
        TxtSlideIcon.Text = "▶️";
        TxtSlideLabel.Text = "연속보기";
    }

    private ExplorerItem? CurrentViewerItem =>
        _currentViewerIndex >= 0 && _currentViewerIndex < _imageItemsOnly.Count ? _imageItemsOnly[_currentViewerIndex] : null;

    private async void BtnViewerDelete_Click(object sender, RoutedEventArgs e) => await DeleteCurrentViewerItemAsync(permanent: false);

    private async Task DeleteCurrentViewerItemAsync(bool permanent)
    {
        var item = CurrentViewerItem;
        if (item == null || item.IsZipEntry) return;
        string note = permanent
            ? "⚠️ 휴지통을 거치지 않고 즉시 영구 삭제되며 복구할 수 없습니다!"
            : "💡 Windows 휴지통으로 이동되어 언제든 복구할 수 있어요. (영구 삭제: Alt+Del)";
        if (!SiamDialog.ConfirmDelete(this, item.DisplayName, permanent, note)) return;
        try
        {
            if (permanent)
            {
                File.Delete(item.FullPath);
            }
            else if (_enableFileUndo)
            {
                string batchDir = Path.Combine(UndoTrashRoot, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(batchDir);
                string backup = Path.Combine(batchDir, Path.GetFileName(item.FullPath));
                File.Move(item.FullPath, backup);
                RecordFileUndo(FileUndoKind.Delete, new List<FileUndoEntry> { new(item.FullPath, backup, false) });
            }
            else
            {
                SiamDialog.SendToRecycleBin(item.FullPath);
            }
            int nextIdx = _currentViewerIndex;
            _allItems.Remove(item);
            _visibleItems.Remove(item);
            _imageItemsOnly.Remove(item);
            if (_imageItemsOnly.Count == 0) { ExitViewerMode(); RebuildVirtualizedRows(); }
            else await ShowViewerItemAsync(Math.Min(nextIdx, _imageItemsOnly.Count - 1));
        }
        catch (Exception ex) { SiamDialog.ShowInfo(this, "삭제 오류", $"삭제 실패: {ex.Message}", SiamDialogMood.Warning); }
    }

    private void BtnViewerRename_Click(object sender, RoutedEventArgs e)
    {
        var item = CurrentViewerItem;
        if (item == null || item.IsZipEntry) return;
        string? newName = SiamDialog.ShowRename(this, item.DisplayName);
        if (string.IsNullOrWhiteSpace(newName) || newName == item.DisplayName) return;
        try
        {
            string dst = Path.Combine(Path.GetDirectoryName(item.FullPath)!, newName.Trim());
            File.Move(item.FullPath, dst);
            RecordFileUndo(FileUndoKind.Rename, new List<FileUndoEntry> { new(item.FullPath, dst, false) });
            NavigateTo(_currentFolder, recordHistory: false, selectAndOpenFile: dst);
        }
        catch (Exception ex) { SiamDialog.ShowInfo(this, "이름 변경 오류", $"이름 변경 실패: {ex.Message}", SiamDialogMood.Warning); }
    }

    private void BtnViewerEdit_Click(object sender, RoutedEventArgs e)
    {
        if (BtnViewerEdit.ContextMenu != null)
        {
            BtnViewerEdit.ContextMenu.PlacementTarget = BtnViewerEdit;
            BtnViewerEdit.ContextMenu.IsOpen = true;
        }
    }

    private void BtnViewerMore_Click(object sender, RoutedEventArgs e)
    {
        if (BtnViewerMore.ContextMenu != null)
        {
            BtnViewerMore.ContextMenu.PlacementTarget = BtnViewerMore;
            BtnViewerMore.ContextMenu.IsOpen = true;
        }
    }

    private async void ViewerEditDecorate_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentViewerItem is { IsZipEntry: false } item)
        {
            int n = await ImageToolsHelper.ShowDecorateDialogAsync(this, new List<ExplorerItem> { item });
            if (n > 0) TxtStatusRight.Text = "샴씨 꾸미기 저장 완료 ✨";
        }
    }

    private async void ViewerEditResize_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentViewerItem is { IsZipEntry: false } item)
        {
            int n = await ImageToolsHelper.ShowResizeDialogAsync(this, new List<ExplorerItem> { item });
            if (n > 0) TxtStatusRight.Text = "크기변경 저장 완료 📐";
        }
    }

    private async void ViewerEditConvert_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentViewerItem is { IsZipEntry: false } item)
        {
            int n = await ImageToolsHelper.ShowConvertDialogAsync(this, new List<ExplorerItem> { item });
            if (n > 0) TxtStatusRight.Text = "포맷변환 저장 완료 🔄";
        }
    }

    private void ViewerOpenExternal_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentViewerItem is { IsZipEntry: false } item && File.Exists(item.FullPath))
            try { Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true }); } catch { }
    }

    private void ViewerToggleInfo_Click(object sender, RoutedEventArgs e)
    {
        _infoPanelVisible = !_infoPanelVisible;
        InfoColumn.Width = _infoPanelVisible ? new GridLength(250) : new GridLength(0);
    }

    private async void ViewerPrint_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentViewerItem is { } item) await ImageToolsHelper.PrintImageAsync(item);
    }

    private void ViewerProperties_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentViewerItem is { } item) ImageToolsHelper.ShowPropertiesDialog(this, item);
    }

    private void ViewerRevealExplorer_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentViewerItem is { IsZipEntry: false } item)
            Process.Start("explorer.exe", $"/select,\"{item.FullPath}\"");
    }

    private void BtnBrandHome_Click(object sender, RoutedEventArgs e)
    {
        if (_isViewerMode)
        {
            if (_isFullscreen) ToggleFullscreen();
            ExitViewerMode();
        }
        else if (File.Exists(_currentFolder) && _currentFolder.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            string? dir = Path.GetDirectoryName(_currentFolder);
            if (!string.IsNullOrEmpty(dir)) NavigateTo(dir, recordHistory: true);
        }
    }

    private void BtnBackToGrid_Click(object sender, RoutedEventArgs e) => ExitViewerMode();
    private async void BtnPrev_Click(object sender, RoutedEventArgs e)
    {
        if (_imageItemsOnly.Count == 0) return;
        await ShowViewerItemAsync((_currentViewerIndex - 1 + _imageItemsOnly.Count) % _imageItemsOnly.Count);
    }
    private async void BtnNext_Click(object sender, RoutedEventArgs e)
    {
        if (_imageItemsOnly.Count == 0) return;
        await ShowViewerItemAsync((_currentViewerIndex + 1) % _imageItemsOnly.Count);
    }
    private void BtnZoomIn_Click(object sender, RoutedEventArgs e) { _autoFitMode = false; _zoom = Math.Min(16.0, _zoom * 1.25); ApplyTransform(); }
    private void BtnZoomOut_Click(object sender, RoutedEventArgs e) { _autoFitMode = false; _zoom = Math.Max(0.05, _zoom / 1.25); ApplyTransform(); }
    private void BtnZoom100_Click(object sender, RoutedEventArgs e) => CenterImageAtOriginalSize();
    private void BtnZoomFit_Click(object sender, RoutedEventArgs e)
    {
        if (ViewerImage.Source is BitmapSource bmp) FitImageToViewport(bmp);
    }
    private void BtnRotateLeft_Click(object sender, RoutedEventArgs e)
    {
        _rotation = (_rotation - 90) % 360;
        if (_autoFitMode && ViewerImage.Source is BitmapSource bmp) FitImageToViewport(bmp);
        else ApplyTransform();
    }
    private void BtnRotateRight_Click(object sender, RoutedEventArgs e)
    {
        _rotation = (_rotation + 90) % 360;
        if (_autoFitMode && ViewerImage.Source is BitmapSource bmp) FitImageToViewport(bmp);
        else ApplyTransform();
    }
    private void BtnFlipH_Click(object sender, RoutedEventArgs e) { _flipH = !_flipH; ApplyTransform(); }
    private void BtnCopyImage_Click(object sender, RoutedEventArgs e)
    {
        if (_hasViewerSelection)
        {
            ViewerSelCopyOrig_Click(sender, e);
            return;
        }
        if (ViewerImage.Source is BitmapSource bmp)
        {
            TranslateHelper.CopyImageReliable(bmp);
            TxtStatusRight.Text = "클립보드에 이미지를 복사했습니다 📋";
        }
    }

    private void ViewerCanvasHost_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            _autoFitMode = false;
            _zoom = Math.Clamp(_zoom * (e.Delta > 0 ? 1.15 : 1.0 / 1.15), 0.05, 16.0);
            ApplyTransform();
        }
        else
        {
            if (e.Delta < 0) BtnNext_Click(sender, e);
            else BtnPrev_Click(sender, e);
        }
    }
    private void ViewerCanvasHost_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsDescendantOfElement(e.OriginalSource as DependencyObject, ViewerSelToolbar) ||
            IsDescendantOfElement(e.OriginalSource as DependencyObject, MinimapBorder))
            return;

        if (e.ClickCount == 2)
        {
            ClearViewerSelection();
            BtnZoomFit_Click(sender, e);
            return;
        }

        if (IsViewerZoomedIn() && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            _isLeftPanning = true;
            _leftPanMoved = false;
            _dragStart = e.GetPosition(ViewerCanvasHost);
            _dragStartTx = ImgTranslate.X;
            _dragStartTy = ImgTranslate.Y;
            ClearViewerSelection();
            ViewerCanvasHost.CaptureMouse();
            ViewerCanvasHost.Cursor = Cursors.ScrollAll;
            return;
        }

        _isViewerSelecting = true;
        _viewerSelStart = e.GetPosition(ViewerCanvasHost);
        ClearViewerSelection();
        ViewerCanvasHost.CaptureMouse();
    }

    private bool IsViewerZoomedIn()
    {
        if (ViewerImage.Source is not BitmapSource bmp) return false;
        double vw = Math.Max(200, ViewerCanvasHost.ActualWidth);
        double vh = Math.Max(200, ViewerCanvasHost.ActualHeight);
        return bmp.PixelWidth * _zoom > vw + 4 || bmp.PixelHeight * _zoom > vh + 4;
    }

    private void ViewerCanvasHost_MouseMove(object sender, MouseEventArgs e)
    {
        if (_isLeftPanning && e.LeftButton == MouseButtonState.Pressed)
        {
            var pos = e.GetPosition(ViewerCanvasHost);
            if (Math.Abs(pos.X - _dragStart.X) > 4 || Math.Abs(pos.Y - _dragStart.Y) > 4)
                _leftPanMoved = true;
            ImgTranslate.X = _dragStartTx + (pos.X - _dragStart.X);
            ImgTranslate.Y = _dragStartTy + (pos.Y - _dragStart.Y);
            UpdateMinimap();
            return;
        }

        if (_isRightPanning && e.RightButton == MouseButtonState.Pressed)
        {
            var pos = e.GetPosition(ViewerCanvasHost);
            if (Math.Abs(pos.X - _dragStart.X) > 4 || Math.Abs(pos.Y - _dragStart.Y) > 4)
                _rightPanMoved = true;
            ImgTranslate.X = _dragStartTx + (pos.X - _dragStart.X);
            ImgTranslate.Y = _dragStartTy + (pos.Y - _dragStart.Y);
            UpdateMinimap();
            return;
        }

        if (_isViewerSelecting && e.LeftButton == MouseButtonState.Pressed)
        {
            var cur = e.GetPosition(ViewerCanvasHost);
            double w = Math.Abs(cur.X - _viewerSelStart.X);
            double h = Math.Abs(cur.Y - _viewerSelStart.Y);
            if (w >= 6 || h >= 6)
            {
                double x = Math.Min(_viewerSelStart.X, cur.X);
                double y = Math.Min(_viewerSelStart.Y, cur.Y);
                UpdateViewerSelectionVisual(new Rect(x, y, w, h), showToolbar: false);
            }
        }
    }

    private void ViewerCanvasHost_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isLeftPanning)
        {
            _isLeftPanning = false;
            ViewerCanvasHost.ReleaseMouseCapture();
            ViewerCanvasHost.Cursor = Cursors.Arrow;
            if (!_leftPanMoved)
                ToggleLeftClickZoom(e.GetPosition(ViewerCanvasHost));
            return;
        }

        if (!_isViewerSelecting) return;
        _isViewerSelecting = false;
        ViewerCanvasHost.ReleaseMouseCapture();

        var cur = e.GetPosition(ViewerCanvasHost);
        double w = Math.Abs(cur.X - _viewerSelStart.X);
        double h = Math.Abs(cur.Y - _viewerSelStart.Y);

        if (w < 6 && h < 6)
        {
            // Plain left-click -> toggle zoom in around clicked point / fit back to screen!
            ClearViewerSelection();
            ToggleLeftClickZoom(cur);
            return;
        }

        double x = Math.Min(_viewerSelStart.X, cur.X);
        double y = Math.Min(_viewerSelStart.Y, cur.Y);
        _viewerSelectionRect = new Rect(x, y, w, h);
        _hasViewerSelection = true;
        UpdateViewerSelectionVisual(_viewerSelectionRect, showToolbar: true);
    }

    private void ViewerCanvasHost_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isRightPanning = true;
        _rightPanMoved = false;
        _dragStart = e.GetPosition(ViewerCanvasHost);
        _dragStartTx = ImgTranslate.X;
        _dragStartTy = ImgTranslate.Y;
        ViewerCanvasHost.CaptureMouse();
    }

    private void ViewerCanvasHost_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isRightPanning) return;
        _isRightPanning = false;
        ViewerCanvasHost.ReleaseMouseCapture();
        if (_rightPanMoved)
            e.Handled = true; // Suppress context menu after right-drag panning
    }

    private void ToggleLeftClickZoom(Point clickPt)
    {
        if (ViewerImage.Source is not BitmapSource bmp) return;

        double vw = Math.Max(200, ViewerCanvasHost.ActualWidth);
        double vh = Math.Max(200, ViewerCanvasHost.ActualHeight);
        double fitScale = Math.Min(1.0, Math.Min((vw - 24) / bmp.PixelWidth, (vh - 24) / bmp.PixelHeight));

        if (_zoom <= fitScale * 1.08)
        {
            // Zoom in centered around the clicked point
            double targetZoom = Math.Max(fitScale * 2.0, 1.0);
            double factor = targetZoom / Math.Max(0.01, _zoom);
            double cx = vw / 2.0;
            double cy = vh / 2.0;
            ImgTranslate.X = (ImgTranslate.X - (clickPt.X - cx)) * factor;
            ImgTranslate.Y = (ImgTranslate.Y - (clickPt.Y - cy)) * factor;
            _autoFitMode = false;
            _zoom = Math.Min(8.0, targetZoom);
            ApplyTransform();
        }
        else
        {
            FitImageToViewport(bmp);
        }
    }

    private void UpdateViewerSelectionVisual(Rect r, bool showToolbar)
    {
        ViewerSelRect.Visibility = Visibility.Visible;
        Canvas.SetLeft(ViewerSelRect, r.X);
        Canvas.SetTop(ViewerSelRect, r.Y);
        ViewerSelRect.Width = r.Width;
        ViewerSelRect.Height = r.Height;

        PlaceHandle(SelH_TL, r.Left, r.Top);
        PlaceHandle(SelH_TM, r.Left + r.Width / 2, r.Top);
        PlaceHandle(SelH_TR, r.Right, r.Top);
        PlaceHandle(SelH_ML, r.Left, r.Top + r.Height / 2);
        PlaceHandle(SelH_MR, r.Right, r.Top + r.Height / 2);
        PlaceHandle(SelH_BL, r.Left, r.Bottom);
        PlaceHandle(SelH_BM, r.Left + r.Width / 2, r.Bottom);
        PlaceHandle(SelH_BR, r.Right, r.Bottom);

        if (showToolbar)
        {
            ViewerSelToolbar.Visibility = Visibility.Visible;
            double tbX = Math.Clamp(r.Right - 220, 8, Math.Max(8, ViewerCanvasHost.ActualWidth - 235));
            double tbY = r.Bottom + 8;
            if (tbY + 38 > ViewerCanvasHost.ActualHeight) tbY = Math.Max(8, r.Top - 40);
            Canvas.SetLeft(ViewerSelToolbar, tbX);
            Canvas.SetTop(ViewerSelToolbar, tbY);
        }
        else
        {
            ViewerSelToolbar.Visibility = Visibility.Collapsed;
        }
    }

    private static void PlaceHandle(Rectangle h, double cx, double cy)
    {
        h.Visibility = Visibility.Visible;
        Canvas.SetLeft(h, cx - 3);
        Canvas.SetTop(h, cy - 3);
    }

    private void ClearViewerSelection()
    {
        _hasViewerSelection = false;
        ViewerSelRect.Visibility = Visibility.Collapsed;
        ViewerSelToolbar.Visibility = Visibility.Collapsed;
        foreach (var h in new[] { SelH_TL, SelH_TM, SelH_TR, SelH_ML, SelH_MR, SelH_BL, SelH_BM, SelH_BR })
            h.Visibility = Visibility.Collapsed;
    }

    private BitmapSource? CropViewerSelection(bool displayedSize)
    {
        if (ViewerImage.Source is not BitmapSource bmp) return null;
        if (!_hasViewerSelection) return bmp;

        double vw = Math.Max(1, ViewerCanvasHost.ActualWidth);
        double vh = Math.Max(1, ViewerCanvasHost.ActualHeight);
        double imgLeft = (vw - bmp.PixelWidth * _zoom) / 2.0 + ImgTranslate.X;
        double imgTop = (vh - bmp.PixelHeight * _zoom) / 2.0 + ImgTranslate.Y;

        int px = Math.Clamp((int)Math.Round((_viewerSelectionRect.Left - imgLeft) / _zoom), 0, bmp.PixelWidth - 1);
        int py = Math.Clamp((int)Math.Round((_viewerSelectionRect.Top - imgTop) / _zoom), 0, bmp.PixelHeight - 1);
        int pw = Math.Clamp((int)Math.Round(_viewerSelectionRect.Width / _zoom), 1, bmp.PixelWidth - px);
        int ph = Math.Clamp((int)Math.Round(_viewerSelectionRect.Height / _zoom), 1, bmp.PixelHeight - py);

        var cropped = new CroppedBitmap(bmp, new Int32Rect(px, py, pw, ph));
        cropped.Freeze();

        if (displayedSize && Math.Abs(_zoom - 1.0) > 0.02)
        {
            var scaled = new TransformedBitmap(cropped, new ScaleTransform(_zoom, _zoom));
            scaled.Freeze();
            return scaled;
        }
        return cropped;
    }

    private void ViewerSelCopyOrig_Click(object sender, RoutedEventArgs e)
    {
        var bmp = CropViewerSelection(displayedSize: false);
        if (bmp != null) { TranslateHelper.CopyImageReliable(bmp); TxtStatusRight.Text = $"원본 크기({bmp.PixelWidth}×{bmp.PixelHeight})로 복사됨 📋"; }
    }

    private void ViewerSelCopyView_Click(object sender, RoutedEventArgs e)
    {
        var bmp = CropViewerSelection(displayedSize: true);
        if (bmp != null) { TranslateHelper.CopyImageReliable(bmp); TxtStatusRight.Text = $"보이는 크기({bmp.PixelWidth}×{bmp.PixelHeight})로 복사됨 🖼️"; }
    }

    private void ViewerSelSaveOrig_Click(object sender, RoutedEventArgs e) => SaveViewerCrop(displayedSize: false);
    private void ViewerSelSaveView_Click(object sender, RoutedEventArgs e) => SaveViewerCrop(displayedSize: true);

    private void SaveViewerCrop(bool displayedSize)
    {
        var bmp = CropViewerSelection(displayedSize);
        if (bmp == null) return;
        var dlg = new SaveFileDialog
        {
            FileName = $"SiamCrop_{DateTime.Now:yyyyMMdd_HHmmss}.png",
            Filter = "PNG 이미지 (*.png)|*.png|JPG 이미지 (*.jpg)|*.jpg"
        };
        if (dlg.ShowDialog() == true)
        {
            BitmapEncoder enc = Path.GetExtension(dlg.FileName).Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                ? new JpegBitmapEncoder { QualityLevel = 92 }
                : new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = new FileStream(dlg.FileName, FileMode.Create);
            enc.Save(fs);
            TxtStatusRight.Text = $"저장 완료: {Path.GetFileName(dlg.FileName)} 💾";
        }
    }

    private void ViewerSelZoom_Click(object sender, RoutedEventArgs e)
    {
        if (!_hasViewerSelection || ViewerImage.Source is not BitmapSource) return;
        double vw = Math.Max(200, ViewerCanvasHost.ActualWidth);
        double vh = Math.Max(200, ViewerCanvasHost.ActualHeight);
        double factor = Math.Min((vw - 40) / Math.Max(10, _viewerSelectionRect.Width),
                                 (vh - 40) / Math.Max(10, _viewerSelectionRect.Height));
        double selCx = _viewerSelectionRect.Left + _viewerSelectionRect.Width / 2.0;
        double selCy = _viewerSelectionRect.Top + _viewerSelectionRect.Height / 2.0;

        ImgTranslate.X = (ImgTranslate.X - (selCx - vw / 2.0)) * factor;
        ImgTranslate.Y = (ImgTranslate.Y - (selCy - vh / 2.0)) * factor;
        _autoFitMode = false;
        _zoom = Math.Clamp(_zoom * factor, 0.05, 16.0);
        ClearViewerSelection();
        ApplyTransform();
    }

    private void ViewerTranslateGemini_Click(object sender, RoutedEventArgs e) => LaunchViewerTranslate(TranslateProvider.Gemini);
    private void ViewerTranslatePapago_Click(object sender, RoutedEventArgs e) => LaunchViewerTranslate(TranslateProvider.Papago);
    private void ViewerTranslateGoogle_Click(object sender, RoutedEventArgs e) => LaunchViewerTranslate(TranslateProvider.GoogleTranslate);

    private async void LaunchViewerTranslate(TranslateProvider provider)
    {
        var bmp = CropViewerSelection(displayedSize: false);
        TxtStatusRight.Text = "번역 미니창에 이미지와 프롬프트를 입력하는 중... 🌐";
        await TranslateHelper.OpenMiniTranslatorAsync(bmp, provider);
        TxtStatusRight.Text = "번역 준비 완료! 미니창에서 Enter만 누르세요 🌐";
    }

    // ==================== NAVIGATOR MINIMAP ====================

    private void UpdateMinimap()
    {
        if (!_isViewerMode || _minimapDismissed || ViewerImage.Source is not BitmapSource bmp)
        {
            MinimapBorder.Visibility = Visibility.Collapsed;
            return;
        }

        double vw = Math.Max(1, ViewerCanvasHost.ActualWidth);
        double vh = Math.Max(1, ViewerCanvasHost.ActualHeight);
        double dispW = bmp.PixelWidth * _zoom;
        double dispH = bmp.PixelHeight * _zoom;

        if (dispW <= vw + 8 && dispH <= vh + 8)
        {
            MinimapBorder.Visibility = Visibility.Collapsed;
            return;
        }

        MinimapBorder.Visibility = Visibility.Visible;
        if (MinimapImage.Source != bmp) MinimapImage.Source = bmp;

        double mw = MinimapHost.Width;
        double mh = MinimapHost.Height;
        double mScale = Math.Min(mw / bmp.PixelWidth, mh / bmp.PixelHeight);
        double mapImgW = bmp.PixelWidth * mScale;
        double mapImgH = bmp.PixelHeight * mScale;
        double mapOffX = (mw - mapImgW) / 2.0;
        double mapOffY = (mh - mapImgH) / 2.0;

        double imgLeft = (vw - dispW) / 2.0 + ImgTranslate.X;
        double imgTop = (vh - dispH) / 2.0 + ImgTranslate.Y;

        double visLeftFrac = Math.Clamp(-imgLeft / dispW, 0, 1);
        double visTopFrac = Math.Clamp(-imgTop / dispH, 0, 1);
        double visRightFrac = Math.Clamp((vw - imgLeft) / dispW, 0, 1);
        double visBottomFrac = Math.Clamp((vh - imgTop) / dispH, 0, 1);

        double rx = mapOffX + visLeftFrac * mapImgW;
        double ry = mapOffY + visTopFrac * mapImgH;
        double rw = Math.Max(8, (visRightFrac - visLeftFrac) * mapImgW);
        double rh = Math.Max(8, (visBottomFrac - visTopFrac) * mapImgH);

        MinimapViewGeom.Rect = new Rect(rx, ry, rw, rh);
        Canvas.SetLeft(MinimapViewFrame, rx);
        Canvas.SetTop(MinimapViewFrame, ry);
        MinimapViewFrame.Width = rw;
        MinimapViewFrame.Height = rh;
    }

    private void Minimap_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _isMinimapDragging = true;
        MinimapHost.CaptureMouse();
        PanFromMinimapPoint(e.GetPosition(MinimapHost));
        e.Handled = true;
    }

    private void Minimap_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isMinimapDragging || e.LeftButton != MouseButtonState.Pressed) return;
        PanFromMinimapPoint(e.GetPosition(MinimapHost));
    }

    private void Minimap_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _isMinimapDragging = false;
        MinimapHost.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void PanFromMinimapPoint(Point pt)
    {
        if (ViewerImage.Source is not BitmapSource bmp) return;
        double mw = MinimapHost.Width;
        double mh = MinimapHost.Height;
        double mScale = Math.Min(mw / bmp.PixelWidth, mh / bmp.PixelHeight);
        double mapImgW = bmp.PixelWidth * mScale;
        double mapImgH = bmp.PixelHeight * mScale;
        double mapOffX = (mw - mapImgW) / 2.0;
        double mapOffY = (mh - mapImgH) / 2.0;

        double fx = Math.Clamp((pt.X - mapOffX) / Math.Max(1, mapImgW), 0, 1);
        double fy = Math.Clamp((pt.Y - mapOffY) / Math.Max(1, mapImgH), 0, 1);

        double dispW = bmp.PixelWidth * _zoom;
        double dispH = bmp.PixelHeight * _zoom;
        ImgTranslate.X = (0.5 - fx) * dispW;
        ImgTranslate.Y = (0.5 - fy) * dispH;
        UpdateMinimap();
    }

    private void BtnCloseMinimap_Click(object sender, RoutedEventArgs e)
    {
        _minimapDismissed = true;
        MinimapBorder.Visibility = Visibility.Collapsed;
        e.Handled = true;
    }

    private static bool IsDescendantOfElement(DependencyObject? source, DependencyObject target)
    {
        while (source != null)
        {
            if (source == target) return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (_isInternalDragging)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }
    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (_isInternalDragging) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            OpenPath(files[0]);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox) return;

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.F11) { ToggleFullscreen(); e.Handled = true; return; }
        if (key == Key.F5 && !_isViewerMode) { BtnRefresh_Click(sender, e); e.Handled = true; return; }

        if (!_isViewerMode)
        {
            if (alt && key == Key.Left) { BtnBack_Click(sender, e); e.Handled = true; }
            else if (alt && key == Key.Right) { BtnForward_Click(sender, e); e.Handled = true; }
            else if (key == Key.Back) { BtnUp_Click(sender, e); e.Handled = true; }
            else if (key == Key.Enter)
            {
                var target = _selectedItems.LastOrDefault();
                if (target != null) OpenExplorerItem(target);
                else BtnViewLarge_Click(sender, e);
                e.Handled = true;
            }
            else if (key == Key.F2) { BtnRenameFile_Click(sender, e); e.Handled = true; }
            else if (key == Key.Delete) { DeleteSelectedFiles(permanent: alt || shift); e.Handled = true; }
            else if (!alt && !ctrl && !IsFocusInsideTree() && key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End)
            {
                MoveGridSelection(key, shift);
                e.Handled = true;
            }
            else if (ctrl && e.Key == Key.A)
            {
                _selectedItems.Clear();
                foreach (var it in _visibleItems)
                {
                    if (it.IsParent) continue;
                    it.IsSelected = true;
                    _selectedItems.Add(it);
                }
                UpdateStatusBar();
                e.Handled = true;
            }
            else if (ctrl && e.Key == Key.N) { BtnNewFolder_Click(sender, e); e.Handled = true; }
            else if (ctrl && e.Key == Key.Z && _enableFileUndo) { UndoLastFileOperation(); e.Handled = true; }
            else if (ctrl && e.Key == Key.C) { BtnCopyFiles_Click(sender, e); e.Handled = true; }
            else if (ctrl && e.Key == Key.X) { BtnCutFiles_Click(sender, e); e.Handled = true; }
            else if (ctrl && e.Key == Key.V) { BtnPasteFiles_Click(sender, e); e.Handled = true; }
            else if (ctrl && e.Key == Key.T) { CtxRotate_Click(sender, e); e.Handled = true; }
            else if (ctrl && e.Key == Key.R) { CtxResize_Click(sender, e); e.Handled = true; }
            else if (ctrl && e.Key == Key.E) { CtxConvert_Click(sender, e); e.Handled = true; }
            else if (ctrl && e.Key == Key.P) { CtxPrint_Click(sender, e); e.Handled = true; }
            return;
        }

        switch (key)
        {
            case Key.Escape:
                if (_isFullscreen) ToggleFullscreen();
                else ExitViewerMode();
                e.Handled = true;
                break;
            case Key.Enter:
                if (_isFullscreen) ToggleFullscreen();
                ExitViewerMode();
                e.Handled = true;
                break;
            case Key.Right or Key.Space or Key.PageDown:
                BtnNext_Click(sender, e); e.Handled = true; break;
            case Key.Left or Key.Back or Key.PageUp:
                BtnPrev_Click(sender, e); e.Handled = true; break;
            case Key.OemPlus or Key.Add:
                BtnZoomIn_Click(sender, e); e.Handled = true; break;
            case Key.OemMinus or Key.Subtract:
                BtnZoomOut_Click(sender, e); e.Handled = true; break;
            case Key.D0 or Key.NumPad0:
                BtnZoomFit_Click(sender, e); e.Handled = true; break;
            case Key.D1 or Key.NumPad1:
                BtnZoom100_Click(sender, e); e.Handled = true; break;
            case Key.R:
                BtnRotateRight_Click(sender, e); e.Handled = true; break;
            case Key.L:
                BtnRotateLeft_Click(sender, e); e.Handled = true; break;
            case Key.C when ctrl:
                BtnCopyImage_Click(sender, e); e.Handled = true; break;
            case Key.Delete:
                _ = DeleteCurrentViewerItemAsync(permanent: alt || shift); e.Handled = true; break;
            case Key.F2:
                BtnViewerRename_Click(sender, e); e.Handled = true; break;
            case Key.P when ctrl:
                ViewerPrint_Click(sender, e); e.Handled = true; break;
        }
    }

    private bool IsFocusInsideTree()
    {
        DependencyObject? cur = Keyboard.FocusedElement as DependencyObject;
        while (cur != null)
        {
            if (cur == FolderTree) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void MoveGridSelection(Key key, bool shift)
    {
        var selectable = _visibleItems.Where(x => !x.IsParent).ToList();
        if (selectable.Count == 0) return;

        int cols = Math.Max(1, _lastGridCols);
        var current = _selectedItems.LastOrDefault();
        int curIdx = current != null ? selectable.IndexOf(current) : -1;

        int nextIdx;
        if (curIdx < 0)
        {
            nextIdx = 0;
        }
        else
        {
            nextIdx = key switch
            {
                Key.Left => Math.Max(0, curIdx - 1),
                Key.Right => Math.Min(selectable.Count - 1, curIdx + 1),
                Key.Up => Math.Max(0, curIdx - cols),
                Key.Down => Math.Min(selectable.Count - 1, curIdx + cols),
                Key.Home => 0,
                Key.End => selectable.Count - 1,
                _ => curIdx
            };
        }

        var target = selectable[nextIdx];
        SelectItem(target, ctrl: false, shift: shift);

        if (ThumbListBox.ItemsSource is List<ThumbnailRow> rows)
        {
            var row = rows.FirstOrDefault(r => r.Items.Contains(target));
            if (row != null) ThumbListBox.ScrollIntoView(row);
        }
    }

    private void ToggleFullscreen()
    {
        if (!_isFullscreen)
        {
            _prevWindowState = WindowState;
            _prevWindowStyle = WindowStyle;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
            _isFullscreen = true;
        }
        else
        {
            WindowStyle = _prevWindowStyle;
            WindowState = _prevWindowState;
            _isFullscreen = false;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
