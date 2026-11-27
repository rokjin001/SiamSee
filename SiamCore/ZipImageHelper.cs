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

    private static readonly ConcurrentDictionary<string, int> DetectedCodePages = new(StringComparer.OrdinalIgnoreCase);

    static ZipImageHelper()
    {
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
    }

    private static int DetectBestCodePage(string zipPath)
    {
        if (DetectedCodePages.TryGetValue(zipPath, out int cached))
            return cached;

        int bestCp = 949;
        try
        {
            // Check raw filename bytes from ZIP Central Directory headers (only non-ASCII entries without UTF-8 flag bit 11)
            var rawNames = ReadNonUtf8RawEntryNames(zipPath);
            if (rawNames.Count == 0)
            {
                bestCp = 65001; // Pure ASCII or properly flagged UTF-8
            }
            else if (AllValidStrictUtf8(rawNames))
            {
                bestCp = 65001; // Unflagged UTF-8 (macOS/Linux/modern tools)
            }
            else
            {
                int scoreKr = ScoreRawBytes(rawNames, 949, isJapanese: false);
                int scoreJp = ScoreRawBytes(rawNames, 932, isJapanese: true);
                bestCp = scoreJp > scoreKr ? 932 : 949;
            }
        }
        catch { }

        DetectedCodePages[zipPath] = bestCp;
        return bestCp;
    }

    private static List<byte[]> ReadNonUtf8RawEntryNames(string zipPath)
    {
        var result = new List<byte[]>();
        using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var br = new BinaryReader(fs);

        // Locate End of Central Directory (EOCD: 0x06054b50) near end of file
        long searchStart = Math.Max(0, fs.Length - 65557);
        fs.Position = searchStart;
        byte[] tail = br.ReadBytes((int)(fs.Length - searchStart));
        int eocdIdx = -1;
        for (int i = tail.Length - 22; i >= 0; i--)
        {
            if (tail[i] == 0x50 && tail[i + 1] == 0x4B && tail[i + 2] == 0x05 && tail[i + 3] == 0x06)
            {
                eocdIdx = i;
                break;
            }
        }
        if (eocdIdx < 0) return result;

        int cdOffset = BitConverter.ToInt32(tail, eocdIdx + 16);
        int cdSize = BitConverter.ToInt32(tail, eocdIdx + 12);
        if (cdOffset < 0 || cdOffset >= fs.Length) return result;

        fs.Position = cdOffset;
        long cdEnd = Math.Min(fs.Length, (long)cdOffset + cdSize);

        while (fs.Position + 46 <= cdEnd && result.Count < 100)
        {
            uint sig = br.ReadUInt32();
            if (sig != 0x02014B50) break;
            br.ReadUInt16(); // version made by
            br.ReadUInt16(); // version needed
            ushort flags = br.ReadUInt16();
            br.ReadBytes(18); // method..uncompSize
            ushort nameLen = br.ReadUInt16();
            ushort extraLen = br.ReadUInt16();
            ushort commentLen = br.ReadUInt16();
            br.ReadBytes(12); // disk..localHeaderOffset
            byte[] nameBytes = br.ReadBytes(nameLen);
            if (extraLen + commentLen > 0) fs.Seek(extraLen + commentLen, SeekOrigin.Current);

            bool isUtf8Flag = (flags & 0x0800) != 0;
            bool hasNonAscii = nameBytes.Any(b => b >= 0x80);
            if (!isUtf8Flag && hasNonAscii)
                result.Add(nameBytes);
        }
        return result;
    }

    private static bool AllValidStrictUtf8(List<byte[]> rawNames)
    {
        var utf8Strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        try
        {
            foreach (var bytes in rawNames)
                _ = utf8Strict.GetString(bytes);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int ScoreRawBytes(List<byte[]> rawNames, int codePage, bool isJapanese)
    {
        var enc = Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        int score = 0;

        foreach (var bytes in rawNames)
        {
            string decoded;
            try
            {
                decoded = enc.GetString(bytes);
            }
            catch
            {
                // Byte sequence is NOT even legal in this codepage -> heavy penalty!
                score -= 100;
                continue;
            }

            foreach (char ch in decoded)
            {
                if (ch < 0x80) continue; // ASCII is neutral
                if (isJapanese)
                {
                    // Full-width Hiragana & Katakana strongly indicate Japanese Shift-JIS
                    if ((ch >= '\u3041' && ch <= '\u3096') || (ch >= '\u30A1' && ch <= '\u30F6') || ch == '\u30FC')
                        score += 18;
                    else if (ch >= '\u4E00' && ch <= '\u9FFF')
                        score += 5;
                    // Half-width Katakana (U+FF66-U+FF9F) is a classic symptom of Korean CP949 misread as Shift-JIS!
                    else if (ch >= '\uFF61' && ch <= '\uFF9F')
                        score -= 20;
                    else if (ch >= '\uAC00' && ch <= '\uD7A3')
                        score -= 15;
                    else
                        score -= 6;
                }
                else
                {
                    // Hangul syllables strongly indicate Korean CP949
                    if (ch >= '\uAC00' && ch <= '\uD7A3')
                        score += 18;
                    else if (ch >= '\u4E00' && ch <= '\u9FFF')
                        score += 3;
                    else if ((ch >= '\u3041' && ch <= '\u3096') || (ch >= '\u30A1' && ch <= '\u30F6'))
                        score -= 10;
                    else
                        score -= 8; // Box-drawing / rare symbols from Japanese misread as CP949
                }
            }
        }
        return score;
    }

    private static ZipArchive OpenZipRead(string zipPath)
    {
        try
        {
            int cp = DetectBestCodePage(zipPath);
            if (cp == 65001) return ZipFile.OpenRead(zipPath);
            return ZipFile.Open(zipPath, ZipArchiveMode.Read, Encoding.GetEncoding(cp));
        }
        catch
        {
            return ZipFile.OpenRead(zipPath);
        }
    }

    public static (List<ZipFolderEntryInfo> Folders, List<ZipImageEntryInfo> Files) ListAtSubPath(string zipPath, string subPath)
    {
        string prefix = NormalizeSubPath(subPath);
        var folderSamples = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var files = new List<ZipImageEntryInfo>();

        try
        {
            using var zip = OpenZipRead(zipPath);
            foreach (var entry in zip.Entries)
            {
                string norm = entry.FullName.Replace('\\', '/').TrimStart('/');
                if (string.IsNullOrEmpty(norm)) continue;

                if (prefix.Length > 0)
                {
                    if (!norm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    norm = norm.Substring(prefix.Length);
                    if (string.IsNullOrEmpty(norm)) continue;
                }

                int slashIdx = norm.IndexOf('/');
                if (slashIdx >= 0)
                {
                    // Entry is inside a child folder
                    string childFolderName = norm.Substring(0, slashIdx);
                    if (string.IsNullOrEmpty(childFolderName)) continue;

                    if (!folderSamples.TryGetValue(childFolderName, out var samples))
                    {
                        samples = new List<string>(4);
                        folderSamples[childFolderName] = samples;
                    }

                    if (samples.Count < 4 && !string.IsNullOrEmpty(entry.Name) && ThumbnailService.IsSupportedImage(entry.Name))
                        samples.Add(entry.FullName);
                }
                else if (!string.IsNullOrEmpty(entry.Name) && ThumbnailService.IsSupportedImage(entry.Name))
                {
                    // Direct file inside this subPath
                    files.Add(new ZipImageEntryInfo(
                        entry.FullName,
                        entry.Name,
                        entry.Length,
                        entry.LastWriteTime.LocalDateTime));
                }
            }
        }
        catch { }

        var folders = folderSamples
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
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
            using var zip = OpenZipRead(zipPath);
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue; // directory entry
                if (!ThumbnailService.IsSupportedImage(entry.Name)) continue;
                list.Add(new ZipImageEntryInfo(
                    entry.FullName,
                    entry.Name,
                    entry.Length,
                    entry.LastWriteTime.LocalDateTime));
            }
        }
        catch { }
        return list;
    }

    public static byte[]? ReadEntryBytes(string zipPath, string entryFullName)
    {
        try
        {
            using var zip = OpenZipRead(zipPath);
            var entry = zip.GetEntry(entryFullName);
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

        return DecodeImageBytes(bytes, targetSize);
    }

    public static BitmapSource? LoadFullImage(string zipPath, string entryFullName)
    {
        var bytes = ReadEntryBytes(zipPath, entryFullName);
        if (bytes == null || bytes.Length == 0) return null;

        if (PsdFastReader.IsPsdFile(entryFullName))
            return PsdFastReader.LoadFullCompositeFromBytes(bytes);

        return DecodeImageBytes(bytes, 0);
    }

    public static string? ExtractToTempFile(string zipPath, string entryFullName)
    {
        try
        {
            var bytes = ReadEntryBytes(zipPath, entryFullName);
            if (bytes == null) return null;
            string dir = Path.Combine(Path.GetTempPath(), "SiamSeeZipExtract");
            Directory.CreateDirectory(dir);
            string safeName = Path.GetFileName(entryFullName);
            string outPath = Path.Combine(dir, safeName);
            File.WriteAllBytes(outPath, bytes);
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

        using var zip = OpenZipRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            string targetPath = Path.GetFullPath(Path.Combine(fullDest, entry.FullName));
            if (!targetPath.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase))
                continue; // Zip-Slip guard

            if (string.IsNullOrEmpty(entry.Name))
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

    public static int ExtractEntriesToDirectory(string zipPath, IEnumerable<string> entryFullNames, string destDir)
    {
        Directory.CreateDirectory(destDir);
        int count = 0;
        var set = new HashSet<string>(entryFullNames, StringComparer.OrdinalIgnoreCase);

        using var zip = OpenZipRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name) || !set.Contains(entry.FullName)) continue;
            string outPath = Path.Combine(destDir, Path.GetFileName(entry.Name));
            entry.ExtractToFile(outPath, overwrite: true);
            count++;
        }
        return count;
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
