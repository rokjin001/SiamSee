using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;
using SiamCore;

namespace SiamSee.Models;

public enum ExplorerItemKind
{
    ParentFolder,
    Folder,
    Zip,
    Image,
    OtherFile
}

public sealed class ExplorerItem : INotifyPropertyChanged
{
    public ExplorerItemKind Kind { get; }
    public string FullPath { get; }
    public string? ZipPath { get; }
    public string? ZipEntryName { get; }
    public bool IsZipEntry => !string.IsNullOrEmpty(ZipPath);
    public string DisplayName { get; set; }
    public string Extension { get; }
    public bool IsPsd { get; }
    public bool IsClip { get; }
    public bool IsPdf { get; }
    public bool HasCornerBadge => IsPsd || IsClip;
    public long FileSize { get; }
    public DateTime LastWriteTime { get; }

    public bool IsParent => Kind == ExplorerItemKind.ParentFolder;
    public bool IsFolder => Kind == ExplorerItemKind.Folder;
    public bool IsZip => Kind == ExplorerItemKind.Zip; // All supported archive files (ZIP, 7Z, RAR, TAR, GZ, ALZ, EGG...)
    public bool IsBrowsableZip => IsZip && ZipImageHelper.IsBrowsableZip(FullPath);
    public bool IsImage => Kind == ExplorerItemKind.Image;
    public bool IsOtherFile => Kind == ExplorerItemKind.OtherFile;
    public bool IsAnyFolder => Kind is ExplorerItemKind.ParentFolder or ExplorerItemKind.Folder;

    public string SizeText => IsAnyFolder ? "" : FormatSize(FileSize);
    public string DateText => LastWriteTime > DateTime.MinValue ? LastWriteTime.ToString("yyyy-MM-dd HH:mm") : "";
    public string TypeText => IsParent ? "상위 폴더" : IsFolder ? "폴더" : IsZip ? $"{BadgeText} 압축파일" : IsImage ? $"{BadgeText} 이미지" : $"{BadgeText} 파일";
    public string BadgeText => IsPsd ? "PSD" : IsClip ? "CLIP" : Extension.TrimStart('.').ToUpperInvariant();

    private BitmapSource? _thumbnail;
    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set { _thumbnail = value; OnPropertyChanged(); }
    }

    // For folder cards: up to 4 (2x2) miniature preview thumbnails inside the folder icon!
    private BitmapSource? _folderPreview1;
    public BitmapSource? FolderPreview1
    {
        get => _folderPreview1;
        set { _folderPreview1 = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasFolderPreview)); OnPropertyChanged(nameof(HasPreview1)); }
    }

    private BitmapSource? _folderPreview2;
    public BitmapSource? FolderPreview2
    {
        get => _folderPreview2;
        set { _folderPreview2 = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasFolderPreview)); OnPropertyChanged(nameof(HasPreview2)); }
    }

    private BitmapSource? _folderPreview3;
    public BitmapSource? FolderPreview3
    {
        get => _folderPreview3;
        set { _folderPreview3 = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasFolderPreview)); OnPropertyChanged(nameof(HasPreview3)); }
    }

    private BitmapSource? _folderPreview4;
    public BitmapSource? FolderPreview4
    {
        get => _folderPreview4;
        set { _folderPreview4 = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasFolderPreview)); OnPropertyChanged(nameof(HasPreview4)); }
    }

    public bool HasPreview1 => _folderPreview1 != null;
    public bool HasPreview2 => _folderPreview2 != null;
    public bool HasPreview3 => _folderPreview3 != null;
    public bool HasPreview4 => _folderPreview4 != null;
    public bool HasFolderPreview => _folderPreview1 != null || _folderPreview2 != null || _folderPreview3 != null || _folderPreview4 != null;

    private string _dimensionsText = "";
    public string DimensionsText
    {
        get => _dimensionsText;
        set { _dimensionsText = value; OnPropertyChanged(); }
    }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; OnPropertyChanged(); }
    }

    private CancellationTokenSource? _loadCts;
    private int _loadedSize;
    private bool _folderPreviewChecked;
    private readonly List<string>? _zipFolderSamples;

    public static ExplorerItem CreateParent(string parentPath) =>
        new(ExplorerItemKind.ParentFolder, parentPath, "..", "", 0, DateTime.MinValue);

    public static ExplorerItem CreateZipParent(string zipPath, string parentSubPath) =>
        new(ExplorerItemKind.ParentFolder, $"{zipPath}|{parentSubPath}", "..", "", 0, DateTime.MinValue, zipPath, parentSubPath);

    public static ExplorerItem FromDirectory(DirectoryInfo di) =>
        new(ExplorerItemKind.Folder, di.FullName, di.Name, "", 0, di.LastWriteTime);

    public static ExplorerItem FromZipFolder(string zipPath, ZipFolderEntryInfo info) =>
        new(ExplorerItemKind.Folder, $"{zipPath}|{info.SubPath}", info.DisplayName, "", 0, DateTime.MinValue, zipPath, info.SubPath, info.SampleImageEntries);

    public static ExplorerItem FromFile(FileInfo fi)
    {
        string ext = fi.Extension.ToLowerInvariant();
        var kind = ZipImageHelper.IsArchiveFile(fi.FullName)
            ? ExplorerItemKind.Zip
            : ThumbnailService.IsSupportedImage(fi.FullName)
                ? ExplorerItemKind.Image
                : ExplorerItemKind.OtherFile;
        string display = ext == ".lnk" ? Path.GetFileNameWithoutExtension(fi.Name) : fi.Name;
        return new(kind, fi.FullName, display, ext, fi.Length, fi.LastWriteTime);
    }

    public static ExplorerItem FromZipEntry(string zipPath, ZipImageEntryInfo info)
    {
        string ext = Path.GetExtension(info.DisplayName).ToLowerInvariant();
        return new(ExplorerItemKind.Image, $"{zipPath}|{info.EntryFullName}", info.DisplayName, ext, info.UncompressedSize, info.LastWriteTime, zipPath, info.EntryFullName);
    }

    private ExplorerItem(ExplorerItemKind kind, string fullPath, string displayName, string ext, long size, DateTime modified, string? zipPath = null, string? zipEntryName = null, List<string>? zipFolderSamples = null)
    {
        Kind = kind;
        FullPath = fullPath;
        ZipPath = zipPath;
        ZipEntryName = zipEntryName;
        _zipFolderSamples = zipFolderSamples;
        DisplayName = displayName;
        Extension = ext;
        IsPsd = ext is ".psd" or ".psb";
        IsClip = ext is ".clip" or ".lip";
        IsPdf = ext == ".pdf";
        FileSize = size;
        LastWriteTime = modified;
    }

    public async void EnsureThumbnailLoaded(ThumbnailService service, int targetSize)
    {
        if (Kind == ExplorerItemKind.ParentFolder || Kind == ExplorerItemKind.Zip)
            return;

        if (Kind == ExplorerItemKind.OtherFile)
        {
            if (_thumbnail != null) return;
            CancelLoad();
            var oCts = new CancellationTokenSource();
            _loadCts = oCts;
            try
            {
                // Run on STA UI Dispatcher at Background priority so Windows Shell COM always succeeds on first load!
                await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    if (oCts.IsCancellationRequested || _thumbnail != null) return;
                    var icon = ShellIconHelper.GetFileIcon(FullPath);
                    if (icon != null) Thumbnail = icon;
                }, System.Windows.Threading.DispatcherPriority.Background);
            }
            catch { }
            return;
        }

        if (Kind == ExplorerItemKind.Folder)
        {
            if (_folderPreviewChecked) return;
            _folderPreviewChecked = true;
            CancelLoad();
            var fCts = new CancellationTokenSource();
            _loadCts = fCts;

            try
            {
                if (IsZipEntry && ZipPath != null && _zipFolderSamples is { Count: > 0 })
                {
                    for (int i = 0; i < Math.Min(4, _zipFolderSamples.Count); i++)
                    {
                        if (fCts.IsCancellationRequested) break;
                        string entryName = _zipFolderSamples[i];
                        var zp = await Task.Run(() => ZipImageHelper.LoadThumbnail(ZipPath, entryName, 160), fCts.Token);
                        if (!fCts.IsCancellationRequested && zp != null)
                        {
                            if (i == 0) FolderPreview1 = zp;
                            else if (i == 1) FolderPreview2 = zp;
                            else if (i == 2) FolderPreview3 = zp;
                            else if (i == 3) FolderPreview4 = zp;
                        }
                    }
                    return;
                }

                var samplePaths = await Task.Run(() =>
                {
                    var found = new List<string>(4);
                    try
                    {
                        foreach (var f in Directory.EnumerateFiles(FullPath))
                        {
                            if (ThumbnailService.IsSupportedImage(f))
                            {
                                found.Add(f);
                                if (found.Count >= 4) break;
                            }
                        }
                    }
                    catch { }
                    return found;
                }, fCts.Token);

                if (fCts.IsCancellationRequested || samplePaths.Count == 0) return;

                var p1 = await service.GetThumbnailAsync(samplePaths[0], 160, fCts.Token);
                if (!fCts.IsCancellationRequested && p1 != null) FolderPreview1 = p1;

                if (samplePaths.Count >= 2 && !fCts.IsCancellationRequested)
                {
                    var p2 = await service.GetThumbnailAsync(samplePaths[1], 160, fCts.Token);
                    if (!fCts.IsCancellationRequested && p2 != null) FolderPreview2 = p2;
                }
                if (samplePaths.Count >= 3 && !fCts.IsCancellationRequested)
                {
                    var p3 = await service.GetThumbnailAsync(samplePaths[2], 160, fCts.Token);
                    if (!fCts.IsCancellationRequested && p3 != null) FolderPreview3 = p3;
                }
                if (samplePaths.Count >= 4 && !fCts.IsCancellationRequested)
                {
                    var p4 = await service.GetThumbnailAsync(samplePaths[3], 160, fCts.Token);
                    if (!fCts.IsCancellationRequested && p4 != null) FolderPreview4 = p4;
                }
            }
            catch (OperationCanceledException) { }
            catch { }
            return;
        }

        // Image / PSD
        if (_thumbnail != null && _loadedSize >= targetSize) return;
        CancelLoad();

        var cts = new CancellationTokenSource();
        _loadCts = cts;

        try
        {
            if (IsZipEntry && ZipPath != null && ZipEntryName != null)
            {
                var zBmp = await Task.Run(() => ZipImageHelper.LoadThumbnail(ZipPath, ZipEntryName, targetSize), cts.Token);
                if (zBmp != null && !cts.IsCancellationRequested)
                {
                    _loadedSize = targetSize;
                    Thumbnail = zBmp;
                    if (string.IsNullOrEmpty(_dimensionsText))
                        DimensionsText = $"{zBmp.PixelWidth} × {zBmp.PixelHeight}";
                }
                return;
            }

            if (IsPsd && string.IsNullOrEmpty(_dimensionsText))
            {
                var meta = await Task.Run(() => PsdFastReader.ReadMetadata(FullPath), cts.Token);
                if (meta != null && !cts.IsCancellationRequested)
                    DimensionsText = $"{meta.Width} × {meta.Height} × {meta.Depth * meta.Channels}";
            }

            var bmp = await service.GetThumbnailAsync(FullPath, targetSize, cts.Token);
            if (bmp != null && !cts.IsCancellationRequested)
            {
                _loadedSize = targetSize;
                Thumbnail = bmp;
                if (!IsPsd && string.IsNullOrEmpty(_dimensionsText))
                    DimensionsText = $"{bmp.PixelWidth} × {bmp.PixelHeight} × 24";
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    public void CancelLoad()
    {
        var cts = Interlocked.Exchange(ref _loadCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }
    }

    public void InvalidateThumbnail()
    {
        CancelLoad();
        _loadedSize = 0;
        _folderPreviewChecked = false;
        _dimensionsText = "";
        Thumbnail = null;
    }

    public void NotifyNameChanged() => OnPropertyChanged(nameof(DisplayName));

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F2} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class ThumbnailRow
{
    public List<ExplorerItem> Items { get; }
    public ThumbnailRow(List<ExplorerItem> items) => Items = items;
}

public sealed class FolderTreeNode : INotifyPropertyChanged
{
    private static readonly FolderTreeNode Dummy = new("__dummy__", "", false, false, false);

    public string Name { get; }
    public string FullPath { get; }
    public bool IsDrive { get; }
    public bool IsZip { get; }
    public string IconGlyph => IsDrive ? "💾" : IsZip ? "🗜️" : "📁";

    public ObservableCollection<FolderTreeNode> Children { get; } = new();

    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            OnPropertyChanged();
            if (_isExpanded) LoadChildrenIfNeeded();
        }
    }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; OnPropertyChanged(); }
    }

    private bool _loaded;

    public FolderTreeNode(string name, string fullPath, bool isDrive = false, bool addDummy = true, bool isZip = false)
    {
        Name = name;
        FullPath = fullPath;
        IsDrive = isDrive;
        IsZip = isZip;
        if (addDummy && !isZip) Children.Add(Dummy);
    }

    public void LoadChildrenIfNeeded()
    {
        if (_loaded || IsZip || string.IsNullOrEmpty(FullPath)) return;
        _loaded = true;
        Children.Clear();

        try
        {
            var dir = new DirectoryInfo(FullPath);
            var subdirs = dir.EnumerateDirectories()
                .Where(d => (d.Attributes & FileAttributes.Hidden) == 0 && (d.Attributes & FileAttributes.System) == 0)
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase);

            foreach (var sub in subdirs)
            {
                // Avoid expensive recursive disk probes per child folder; load lazily when expanded!
                Children.Add(new FolderTreeNode(sub.Name, sub.FullName, isDrive: false, addDummy: true, isZip: false));
            }

            // Also list archive files (ZIP, 7Z, RAR, TAR, GZ, ALZ, EGG...) in the folder tree!
            var archives = dir.EnumerateFiles()
                .Where(f => (f.Attributes & FileAttributes.Hidden) == 0 && ZipImageHelper.IsArchiveFile(f.FullName))
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase);

            foreach (var z in archives)
            {
                Children.Add(new FolderTreeNode(z.Name, z.FullName, isDrive: false, addDummy: false, isZip: true));
            }
        }
        catch { }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
