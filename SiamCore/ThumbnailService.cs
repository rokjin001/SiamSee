using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;

namespace SiamCore;

/// <summary>
/// High-performance asynchronous thumbnail & image loader with:
/// - 2-tier cache (in-memory bounded cache + persistent disk JPEG cache in %LocalAppData%)
/// - Fast-path PSD embedded thumbnail extraction
/// - Bounded multi-core worker concurrency + CancellationToken support for instant scrolling
/// </summary>
public sealed class ThumbnailService
{
    private static readonly HashSet<string> SupportedExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".psd", ".psb", ".clip", ".lip", ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff", ".ico"
    };

    private readonly string _diskCacheDir;
    private readonly ConcurrentDictionary<string, BitmapSource> _memCache = new();
    private readonly ConcurrentQueue<string> _memOrder = new();
    private readonly SemaphoreSlim _concurrency;
    private readonly int _maxMemEntries;

    public ThumbnailService(int maxMemEntries = 600)
    {
        _maxMemEntries = maxMemEntries;
        _concurrency = new SemaphoreSlim(Math.Max(2, Environment.ProcessorCount - 1));
        _diskCacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SiamSuite", "ThumbCache");
        Directory.CreateDirectory(_diskCacheDir);
    }

    public static bool IsSupportedImage(string path) =>
        SupportedExts.Contains(Path.GetExtension(path));

    public Task<BitmapSource?> GetThumbnailAsync(string path, int targetSize, CancellationToken ct)
    {
        string cacheKey = BuildCacheKey(path, targetSize);
        if (_memCache.TryGetValue(cacheKey, out var cached))
            return Task.FromResult<BitmapSource?>(cached);

        return Task.Run(async () =>
        {
            if (ct.IsCancellationRequested) return null;

            await _concurrency.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (ct.IsCancellationRequested) return null;
                if (_memCache.TryGetValue(cacheKey, out var again)) return again;

                // 1. Check disk cache first (instant for previously visited folders)
                string diskPath = Path.Combine(_diskCacheDir, cacheKey + ".jpg");
                if (File.Exists(diskPath))
                {
                    var fromDisk = LoadStandardImage(diskPath, 0);
                    if (fromDisk != null)
                    {
                        AddMemCache(cacheKey, fromDisk);
                        return fromDisk;
                    }
                }

                // 2. Decode fresh
                BitmapSource? bmp = PsdFastReader.IsPsdFile(path)
                    ? PsdFastReader.LoadFastThumbnail(path, targetSize)
                    : ClipFastReader.IsClipFile(path)
                        ? ClipFastReader.LoadPreview(path, targetSize)
                        : LoadStandardImage(path, targetSize);

                if (bmp != null)
                {
                    AddMemCache(cacheKey, bmp);
                    TrySaveDiskCache(diskPath, bmp);
                }

                return bmp;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch
            {
                return null;
            }
            finally
            {
                _concurrency.Release();
            }
        }, ct);
    }

    public static Task<BitmapSource?> LoadFullImageAsync(string path, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            if (ct.IsCancellationRequested) return null;
            return PsdFastReader.IsPsdFile(path)
                ? PsdFastReader.LoadFullComposite(path)
                : ClipFastReader.IsClipFile(path)
                    ? ClipFastReader.LoadPreview(path, 0)
                    : LoadStandardImage(path, 0);
        }, ct);
    }

    public void ClearDiskCache()
    {
        try
        {
            _memCache.Clear();
            while (_memOrder.TryDequeue(out _)) { }
            if (Directory.Exists(_diskCacheDir))
            {
                foreach (var f in Directory.EnumerateFiles(_diskCacheDir, "*.jpg"))
                {
                    try { File.Delete(f); } catch { }
                }
            }
        }
        catch { }
    }

    private void AddMemCache(string key, BitmapSource bmp)
    {
        if (_memCache.TryAdd(key, bmp))
        {
            _memOrder.Enqueue(key);
            while (_memOrder.Count > _maxMemEntries && _memOrder.TryDequeue(out var oldest))
            {
                _memCache.TryRemove(oldest, out _);
            }
        }
    }

    private static BitmapSource? LoadStandardImage(string path, int decodePixelWidth)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.StreamSource = fs;
            if (decodePixelWidth > 0)
                bi.DecodePixelWidth = decodePixelWidth;
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch
        {
            return null;
        }
    }

    private static void TrySaveDiskCache(string diskPath, BitmapSource bmp)
    {
        try
        {
            var enc = new JpegBitmapEncoder { QualityLevel = 84 };
            enc.Frames.Add(BitmapFrame.Create(bmp));
            string tmp = diskPath + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                enc.Save(fs);
            }
            File.Move(tmp, diskPath, overwrite: true);
        }
        catch { }
    }

    private static string BuildCacheKey(string path, int size)
    {
        try
        {
            var fi = new FileInfo(path);
            string raw = $"{path.ToLowerInvariant()}|{fi.LastWriteTimeUtc.Ticks}|{fi.Length}|{size}";
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
            return Convert.ToHexString(hash)[..24];
        }
        catch
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{path}|{size}"));
            return Convert.ToHexString(hash)[..24];
        }
    }
}
