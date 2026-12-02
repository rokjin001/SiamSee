using System.Buffers.Binary;
using System.IO;
using System.Windows.Media.Imaging;

namespace SiamCore;

/// <summary>
/// Ultra-fast clean-room Clip Studio Paint (.clip / .lip) preview extractor.
/// Scans the embedded CanvasPreview PNG block directly from the file without requiring SQLite DLLs.
/// </summary>
public static class ClipFastReader
{
    private static readonly byte[] PngSig = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    public static bool IsClipFile(string path)
    {
        string ext = Path.GetExtension(path);
        return ext.Equals(".clip", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".lip", StringComparison.OrdinalIgnoreCase);
    }

    public static BitmapSource? LoadPreview(string path, int decodePixelWidth = 0)
    {
        try
        {
            byte[]? pngBytes = ExtractBestEmbeddedPng(path);
            if (pngBytes is not { Length: > 32 }) return null;

            using var ms = new MemoryStream(pngBytes, writable: false);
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

    public static BitmapSource? LoadPreviewFromBytes(byte[] clipBytes, int decodePixelWidth = 0)
    {
        try
        {
            using var ms = new MemoryStream(clipBytes, writable: false);
            byte[]? pngBytes = ExtractBestEmbeddedPngFromStream(ms);
            if (pngBytes is not { Length: > 32 }) return null;

            using var pms = new MemoryStream(pngBytes, writable: false);
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.StreamSource = pms;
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

    private static byte[]? ExtractBestEmbeddedPng(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536);
        return ExtractBestEmbeddedPngFromStream(fs);
    }

    private static byte[]? ExtractBestEmbeddedPngFromStream(Stream fs)
    {
        // Clip Studio places CanvasPreview PNG inside the embedded SQLite section (typically within first 8-12MB, or scan chunks)
        const int chunkSize = 256 * 1024;
        const int overlap = 8;
        byte[] buf = new byte[chunkSize + overlap];

        long filePos = 0;
        int carry = 0;
        byte[]? bestPng = null;
        int bestArea = 0;
        int foundCount = 0;

        while (filePos < fs.Length && foundCount < 4)
        {
            int read = fs.Read(buf, carry, chunkSize);
            if (read <= 0) break;
            int total = carry + read;

            int idx = 0;
            while (idx <= total - 8)
            {
                int hit = IndexOfPngSig(buf, idx, total);
                if (hit < 0) break;

                long pngStart = filePos - carry + hit;
                long savedPos = fs.Position;
                if (TryReadCompletePng(fs, pngStart, out byte[]? pngData, out int area) && pngData != null)
                {
                    foundCount++;
                    if (area > bestArea)
                    {
                        bestArea = area;
                        bestPng = pngData;
                    }
                    // If we already found a high-res preview (>= 200px wide), stop scanning immediately!
                    if (area >= 200 * 200) return bestPng;
                }
                fs.Position = savedPos;
                idx = hit + 8;
            }

            filePos += read;
            if (total >= overlap)
            {
                Buffer.BlockCopy(buf, total - overlap, buf, 0, overlap);
                carry = overlap;
            }
            else
            {
                carry = 0;
            }
        }

        return bestPng;
    }

    private static int IndexOfPngSig(byte[] buf, int start, int length)
    {
        int limit = length - 8;
        for (int i = start; i <= limit; i++)
        {
            if (buf[i] == 0x89 && buf[i + 1] == 0x50 && buf[i + 2] == 0x4E && buf[i + 3] == 0x47 &&
                buf[i + 4] == 0x0D && buf[i + 5] == 0x0A && buf[i + 6] == 0x1A && buf[i + 7] == 0x0A)
                return i;
        }
        return -1;
    }

    private static bool TryReadCompletePng(Stream fs, long startPos, out byte[]? pngBytes, out int area)
    {
        pngBytes = null;
        area = 0;
        try
        {
            fs.Position = startPos;
            Span<byte> hdr = stackalloc byte[24]; // 8-byte sig + 4 len + 4 "IHDR" + 4 w + 4 h
            if (ReadExact(fs, hdr) < 24) return false;
            if (hdr[12] != (byte)'I' || hdr[13] != (byte)'H' || hdr[14] != (byte)'D' || hdr[15] != (byte)'R')
                return false;

            int w = (int)BinaryPrimitives.ReadUInt32BigEndian(hdr.Slice(16, 4));
            int h = (int)BinaryPrimitives.ReadUInt32BigEndian(hdr.Slice(20, 4));
            if (w <= 0 || h <= 0 || w > 16000 || h > 16000) return false;

            // Walk PNG chunks from startPos + 8 until IEND
            fs.Position = startPos + 8;
            Span<byte> chunkHdr = stackalloc byte[8];
            long endPos = -1;
            const long maxPngBytes = 25 * 1024 * 1024;

            while (fs.Position + 12 <= fs.Length && (fs.Position - startPos) < maxPngBytes)
            {
                if (ReadExact(fs, chunkHdr) < 8) return false;
                uint chunkLen = BinaryPrimitives.ReadUInt32BigEndian(chunkHdr.Slice(0, 4));
                if (chunkLen > maxPngBytes) return false;

                bool isEnd = chunkHdr[4] == (byte)'I' && chunkHdr[5] == (byte)'E' &&
                             chunkHdr[6] == (byte)'N' && chunkHdr[7] == (byte)'D';
                fs.Seek(chunkLen + 4, SeekOrigin.Current); // data + CRC
                if (isEnd)
                {
                    endPos = fs.Position;
                    break;
                }
            }

            if (endPos <= startPos || endPos - startPos > maxPngBytes) return false;

            int totalLen = (int)(endPos - startPos);
            byte[] data = new byte[totalLen];
            fs.Position = startPos;
            if (ReadExact(fs, data) < totalLen) return false;

            pngBytes = data;
            area = w * h;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int ReadExact(Stream s, Span<byte> buf)
    {
        int total = 0;
        while (total < buf.Length)
        {
            int n = s.Read(buf.Slice(total));
            if (n <= 0) break;
            total += n;
        }
        return total;
    }
}
