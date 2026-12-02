using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows.Media.Imaging;

namespace SiamCore;

public sealed record ZipImageEntryInfo(
    string EntryFullName,
    string DisplayName,
    long UncompressedSize,
    DateTime LastWriteTime);

public sealed record ZipFolderEntryInfo(
    string SubPath,
    string DisplayName,
    List<string> SampleImageEntries);

public static class ZipImageHelper
{
    private static readonly HashSet<string> ArchiveExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".alz", ".egg"
    };

    public static bool IsArchiveFile(string path) =>
        ArchiveExts.Contains(Path.GetExtension(path));

    public static bool IsBrowsableZip(string path) =>
        Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, int> DominantCodePages = new(StringComparer.OrdinalIgnoreCase);
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Encoding Cp949Strict;
    private static readonly Encoding Cp932Strict;
    private static readonly Encoding Cp949Fallback;
    private static readonly Encoding Cp932Fallback;

    static ZipImageHelper()
    {
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
        Cp949Strict = Encoding.GetEncoding(949, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        Cp932Strict = Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        Cp949Fallback = Encoding.GetEncoding(949);
        Cp932Fallback = Encoding.GetEncoding(932);
    }

    /// <summary>
    /// Opens a ZIP archive using Latin1 as the fallback encoding for non-UTF8 entries.
    /// - Entries with the ZIP UTF-8 flag (bit 11) are decoded natively as UTF-8 by .NET.
    /// - Entries without the UTF-8 flag preserve their exact raw bytes 1:1 in char 0x00..0xFF
    ///   without EVER swallowing 0x5C ('\') or corrupting Shift-JIS / CP949 sequences!
    /// </summary>
    private static ZipArchive OpenZipRaw(string zipPath)
    {
        var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        try
        {
            return new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: Encoding.Latin1);
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    private static bool IsAlreadyUnicode(string s)
    {
        for (int i = 0; i < s.Length; i++)
            if (s[i] > 0xFF) return true;
        return false;
    }

    private static bool HasHighBytes(string s)
    {
        for (int i = 0; i < s.Length; i++)
            if (s[i] >= 0x80 && s[i] <= 0xFF) return true;
        return false;
    }

    private static int DetectDominantCodePage(string zipPath, ZipArchive zip)
    {
        if (DominantCodePages.TryGetValue(zipPath, out int cached))
            return cached;

        int totalKr = 0;
        int totalJp = 0;
        int checkedCount = 0;

        foreach (var entry in zip.Entries)
        {
            string raw = entry.FullName;
            if (IsAlreadyUnicode(raw) || !HasHighBytes(raw)) continue;

            byte[] bytes = Encoding.Latin1.GetBytes(raw);
            if (IsValidStrictUtf8(bytes)) continue;

            totalKr += ScoreKoreanCp949(bytes);
            totalJp += ScoreJapaneseShiftJis(bytes);
            if (++checkedCount >= 120) break;
        }

        int dominant = totalJp > totalKr ? 932 : 949;
        DominantCodePages[zipPath] = dominant;
        return dominant;
    }

    /// <summary>
    /// Decodes a raw ZIP entry FullName into a clean normalized '/'-separated Unicode path.
    /// Supports UTF-8 (flagged or unflagged), Japanese Shift-JIS (CP932, preserving dame-moji like 表/ソ/能),
    /// Korean CP949 (KS X 1001), AND mixed Korean+Japanese ZIP archives (per-segment detection)!
    /// </summary>
    private static string DecodeNormalizedPath(string rawFullName, int dominantCp)
    {
        if (string.IsNullOrEmpty(rawFullName)) return "";

        // Already decoded as UTF-8 by .NET (bit 11 flag set) or pure ASCII
        if (IsAlreadyUnicode(rawFullName) || !HasHighBytes(rawFullName))
            return rawFullName.Replace('\\', '/').TrimStart('/');

        byte[] fullBytes = Encoding.Latin1.GetBytes(rawFullName);

        // 1. Unflagged UTF-8 (macOS / Linux / modern archivers)
        if (IsValidStrictUtf8(fullBytes))
            return StrictUtf8.GetString(fullBytes).Replace('\\', '/').TrimStart('/');

        // 2. Decode per '/' segment so mixed Korean + Japanese folder trees BOTH decode cleanly!
        string[] rawParts = rawFullName.Split('/');
        var decodedParts = new List<string>(rawParts.Length);

        foreach (string rawSeg in rawParts)
        {
            if (string.IsNullOrEmpty(rawSeg)) continue;

            string decodedSeg;
            if (!HasHighBytes(rawSeg))
            {
                decodedSeg = rawSeg;
            }
            else
            {
                byte[] segBytes = Encoding.Latin1.GetBytes(rawSeg);
                if (IsValidStrictUtf8(segBytes))
                {
                    decodedSeg = StrictUtf8.GetString(segBytes);
                }
                else
                {
                    int scoreKr = ScoreKoreanCp949(segBytes);
                    int scoreJp = ScoreJapaneseShiftJis(segBytes);

                    int chosenCp;
                    if (scoreJp > scoreKr + 4) chosenCp = 932;
                    else if (scoreKr > scoreJp + 4) chosenCp = 949;
                    else chosenCp = dominantCp;

                    decodedSeg = (chosenCp == 932 ? Cp932Fallback : Cp949Fallback).GetString(segBytes);
                }
            }

            // Split on real Windows '\' separators AFTER Shift-JIS/CP949 decoding
            // so Shift-JIS dame-moji (0x5C trail bytes like 表, ソ, 能) are preserved intact!
            if (decodedSeg.Contains('\\'))
            {
                foreach (var sub in decodedSeg.Split('\\', StringSplitOptions.RemoveEmptyEntries))
                    decodedParts.Add(sub);
            }
            else
            {
                decodedParts.Add(decodedSeg);
            }
        }

        string joined = string.Join('/', decodedParts);
        if (rawFullName.EndsWith('/') || rawFullName.EndsWith('\\'))
            joined += "/";
        return joined;
    }

    private static bool IsValidStrictUtf8(byte[] bytes)
    {
        try
        {
            _ = StrictUtf8.GetString(bytes);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Scores raw bytes as Korean CP949, strictly distinguishing real KS X 1001 Hangul (0xB0..0xC8, 0xA1..0xFE)
    /// from CP949 Extended Hangul (0x81..0xA0) which overlaps Japanese Shift-JIS Kana/Kanji!
    /// </summary>
    private static int ScoreKoreanCp949(byte[] bytes)
    {
        try { _ = Cp949Strict.GetString(bytes); }
        catch { return -200; }

        int score = 0;
        int i = 0;
        while (i < bytes.Length)
        {
            byte b1 = bytes[i];
            if (b1 < 0x80)
            {
                i++;
                continue;
            }
            if (i + 1 >= bytes.Length) return -200;
            byte b2 = bytes[i + 1];
            i += 2;

            // Standard KS X 1001 Korean Hangul syllables (2,350 real everyday Korean syllables)
            if (b1 >= 0xB0 && b1 <= 0xC8 && b2 >= 0xA1 && b2 <= 0xFE)
                score += 22;
            // KS X 1001 Hanja / symbols
            else if (b1 >= 0xCA && b1 <= 0xFD && b2 >= 0xA1 && b2 <= 0xFE)
                score += 6;
            else if (b1 >= 0xA1 && b1 <= 0xAC && b2 >= 0xA1 && b2 <= 0xFE)
                score += 4;
            // CP949 Extended Hangul (0x81..0xA0): almost never appears in real Korean,
            // but is the PRIMARY byte range of Japanese Shift-JIS! Penalize strongly!
            else if (b1 >= 0x81 && b1 <= 0xA0)
                score -= 10;
            else
                score -= 12;
        }
        return score;
    }

    /// <summary>
    /// Scores raw bytes as Japanese Shift-JIS (CP932).
    /// Full-width Hiragana/Katakana and JIS Level-1 Kanji score high;
    /// Half-width Katakana (0xA1..0xDF, which is where Korean KS X 1001 bytes land!) is heavily penalized!
    /// </summary>
    private static int ScoreJapaneseShiftJis(byte[] bytes)
    {
        string decoded;
        try { decoded = Cp932Strict.GetString(bytes); }
        catch { return -200; }

        int score = 0;
        foreach (char ch in decoded)
        {
            if (ch < 0x80) continue;

            // Full-width Hiragana & Katakana (unmistakably Japanese!)
            if ((ch >= '\u3041' && ch <= '\u3096') || (ch >= '\u30A1' && ch <= '\u30FA') || ch == '\u30FC')
                score += 24;
            // CJK Unified Ideographs (Japanese Kanji)
            else if (ch >= '\u4E00' && ch <= '\u9FFF')
                score += 14;
            // Japanese full-width punctuation / brackets (「」『』・、。 etc.)
            else if ((ch >= '\u3000' && ch <= '\u303F') || (ch >= '\uFF01' && ch <= '\uFF5E'))
                score += 10;
            // Half-width Katakana (U+FF61..U+FF9F): classic symptom of Korean CP949 bytes misread as Shift-JIS!
            else if (ch >= '\uFF61' && ch <= '\uFF9F')
                score -= 26;
            else
                score -= 8;
        }
        return score;
    }

    private static bool IsMacJunkPath(string normalizedPath)
    {
        if (normalizedPath.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase) ||
            normalizedPath.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase))
            return true;
        string fileName = Path.GetFileName(normalizedPath.TrimEnd('/'));
        return fileName.StartsWith("._", StringComparison.Ordinal) ||
               fileName.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase);
    }

    public static (List<ZipFolderEntryInfo> Folders, List<ZipImageEntryInfo> Files) ListAtSubPath(string zipPath, string subPath)
    {
        string prefix = NormalizeSubPath(subPath);
        var folderSamples = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var files = new List<ZipImageEntryInfo>();

        try
        {
            using var zip = OpenZipRaw(zipPath);
            int dominantCp = DetectDominantCodePage(zipPath, zip);

            foreach (var entry in zip.Entries)
            {
                string decodedPath = DecodeNormalizedPath(entry.FullName, dominantCp);
                if (string.IsNullOrEmpty(decodedPath) || IsMacJunkPath(decodedPath))
                    continue;

                bool isDirEntry = decodedPath.EndsWith('/');
                string rel = decodedPath;

                if (prefix.Length > 0)
                {
                    if (!rel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    rel = rel.Substring(prefix.Length);
                    if (string.IsNullOrEmpty(rel)) continue;
                }

                int slashIdx = rel.IndexOf('/');
                if (slashIdx >= 0)
                {
                    // Entry is either a child directory ("참고/") or a file/folder inside a child directory ("참고/폴더1/a.png")
                    string childFolderName = rel.Substring(0, slashIdx);
                    if (string.IsNullOrEmpty(childFolderName)) continue;

                    if (!folderSamples.TryGetValue(childFolderName, out var samples))
                    {
                        samples = new List<string>(4);
                        folderSamples[childFolderName] = samples;
                    }

                    if (!isDirEntry && samples.Count < 4)
                    {
                        string leafName = Path.GetFileName(rel);
                        if (!string.IsNullOrEmpty(leafName) && ThumbnailService.IsSupportedImage(leafName))
                            samples.Add(entry.FullName); // store raw key so ReadEntryBytes always finds it!
                    }
                }
                else if (!isDirEntry)
                {
                    // Direct file inside this subPath
                    string leafName = rel;
                    if (!string.IsNullOrEmpty(leafName) && ThumbnailService.IsSupportedImage(leafName))
                    {
                        files.Add(new ZipImageEntryInfo(
                            entry.FullName, // raw key for guaranteed exact lookup in OpenZipRaw
                            leafName,       // clean decoded Unicode display name!
                            entry.Length,
                            entry.LastWriteTime.LocalDateTime));
                    }
                }
            }
        }
        catch { }

        var folders = folderSamples
            .OrderBy(kv => kv.Key, NaturalStringComparer.Instance)
            .Select(kv => new ZipFolderEntryInfo(prefix + kv.Key + "/", kv.Key, kv.Value))
            .ToList();

        return (folders, files);
    }

    public static string NormalizeSubPath(string? subPath)
    {
        if (string.IsNullOrWhiteSpace(subPath)) return "";
        string norm = subPath.Replace('\\', '/').Trim('/');
        return string.IsNullOrEmpty(norm) ? "" : norm + "/";
    }

    public static string GetParentSubPath(string? subPath)
    {
        string norm = NormalizeSubPath(subPath).TrimEnd('/');
        if (string.IsNullOrEmpty(norm)) return "";
        int lastSlash = norm.LastIndexOf('/');
        return lastSlash < 0 ? "" : norm.Substring(0, lastSlash + 1);
    }

    public static List<ZipImageEntryInfo> ListImages(string zipPath)
    {
        var list = new List<ZipImageEntryInfo>();
        try
        {
            using var zip = OpenZipRaw(zipPath);
            int dominantCp = DetectDominantCodePage(zipPath, zip);
            foreach (var entry in zip.Entries)
            {
                string decodedPath = DecodeNormalizedPath(entry.FullName, dominantCp);
                if (string.IsNullOrEmpty(decodedPath) || decodedPath.EndsWith('/') || IsMacJunkPath(decodedPath))
                    continue;
                string leaf = Path.GetFileName(decodedPath);
                if (string.IsNullOrEmpty(leaf) || !ThumbnailService.IsSupportedImage(leaf)) continue;
                list.Add(new ZipImageEntryInfo(
                    entry.FullName,
                    leaf,
                    entry.Length,
                    entry.LastWriteTime.LocalDateTime));
            }
        }
        catch { }
        return list;
    }

    public static byte[]? ReadEntryBytes(string zipPath, string rawEntryFullName)
    {
        try
        {
            using var zip = OpenZipRaw(zipPath);
            var entry = zip.GetEntry(rawEntryFullName);
            if (entry == null) return null;
            using var es = entry.Open();
            using var ms = new MemoryStream((int)Math.Min(entry.Length, 100 * 1024 * 1024));
            es.CopyTo(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    public static BitmapSource? LoadThumbnail(string zipPath, string entryFullName, int targetSize = 200)
    {
        var bytes = ReadEntryBytes(zipPath, entryFullName);
        if (bytes == null || bytes.Length == 0) return null;

        if (PsdFastReader.IsPsdFile(entryFullName))
            return PsdFastReader.LoadFastThumbnailFromBytes(bytes, targetSize);

        if (ClipFastReader.IsClipFile(entryFullName))
            return ClipFastReader.LoadPreviewFromBytes(bytes, targetSize);

        return DecodeImageBytes(bytes, targetSize);
    }

    public static BitmapSource? LoadFullImage(string zipPath, string entryFullName)
    {
        var bytes = ReadEntryBytes(zipPath, entryFullName);
        if (bytes == null || bytes.Length == 0) return null;

        if (PsdFastReader.IsPsdFile(entryFullName))
            return PsdFastReader.LoadFullCompositeFromBytes(bytes);

        if (ClipFastReader.IsClipFile(entryFullName))
            return ClipFastReader.LoadPreviewFromBytes(bytes, 0);

        return DecodeImageBytes(bytes, 0);
    }

    public static string? ExtractToTempFile(string zipPath, string rawEntryFullName)
    {
        try
        {
            using var zip = OpenZipRaw(zipPath);
            int dominantCp = DetectDominantCodePage(zipPath, zip);
            var entry = zip.GetEntry(rawEntryFullName);
            if (entry == null) return null;

            string decoded = DecodeNormalizedPath(entry.FullName, dominantCp);
            string safeName = SanitizeFileName(Path.GetFileName(decoded));
            if (string.IsNullOrEmpty(safeName)) safeName = "extracted_file";

            string dir = Path.Combine(Path.GetTempPath(), "SiamSeeZipExtract");
            Directory.CreateDirectory(dir);
            string outPath = Path.Combine(dir, safeName);
            entry.ExtractToFile(outPath, overwrite: true);
            return outPath;
        }
        catch
        {
            return null;
        }
    }

    public static int ExtractAllToDirectory(string zipPath, string destDir)
    {
        Directory.CreateDirectory(destDir);
        string fullDest = Path.GetFullPath(destDir);
        int count = 0;

        using var zip = OpenZipRaw(zipPath);
        int dominantCp = DetectDominantCodePage(zipPath, zip);

        foreach (var entry in zip.Entries)
        {
            string decoded = DecodeNormalizedPath(entry.FullName, dominantCp);
            if (string.IsNullOrEmpty(decoded) || IsMacJunkPath(decoded)) continue;

            string relOsPath = decoded.Replace('/', Path.DirectorySeparatorChar);
            string targetPath = Path.GetFullPath(Path.Combine(fullDest, relOsPath));
            if (!targetPath.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase))
                continue; // Zip-Slip guard

            if (decoded.EndsWith('/'))
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            entry.ExtractToFile(targetPath, overwrite: true);
            count++;
        }
        return count;
    }

    public static int ExtractEntriesToDirectory(string zipPath, IEnumerable<string> rawEntryFullNames, string destDir)
    {
        Directory.CreateDirectory(destDir);
        int count = 0;
        var set = new HashSet<string>(rawEntryFullNames, StringComparer.Ordinal);

        using var zip = OpenZipRaw(zipPath);
        int dominantCp = DetectDominantCodePage(zipPath, zip);

        foreach (var entry in zip.Entries)
        {
            if (!set.Contains(entry.FullName)) continue;
            string decoded = DecodeNormalizedPath(entry.FullName, dominantCp);
            if (string.IsNullOrEmpty(decoded) || decoded.EndsWith('/')) continue;

            string safeName = SanitizeFileName(Path.GetFileName(decoded));
            if (string.IsNullOrEmpty(safeName)) continue;

            string outPath = Path.Combine(destDir, safeName);
            entry.ExtractToFile(outPath, overwrite: true);
            count++;
        }
        return count;
    }

    private static string SanitizeFileName(string name)
    {
        foreach (char bad in Path.GetInvalidFileNameChars())
            name = name.Replace(bad, '_');
        return name;
    }

    private static BitmapSource? DecodeImageBytes(byte[] bytes, int decodePixelWidth)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.StreamSource = ms;
            if (decodePixelWidth > 0) bi.DecodePixelWidth = decodePixelWidth;
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch
        {
            return null;
        }
    }
}
