using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SiamCore;

public enum TranslateProvider
{
    Gemini,
    Papago,
    GoogleTranslate
}

/// <summary>
/// Bulletproof PNG + opaque Bitmap clipboard helper and single-instance mini-window translator
/// (Gemini / Papago / Google Translate) with automatic image + Korean prompt paste.
/// </summary>
public static class TranslateHelper
{
    private const int SW_RESTORE = 9;
    private const byte VK_CONTROL = 0x11;
    private const byte VK_V = 0x56;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    /// <summary>
    /// Copies a BitmapSource to the Windows Clipboard in BOTH "PNG" format (required by Chromium/Gemini/Discord)
    /// AND opaque Bgr32 DIB/Bitmap format (for Photoshop/Paint/Explorer).
    /// </summary>
    public static void CopyImageReliable(BitmapSource source)
    {
        try
        {
            // Flatten onto opaque white/Bgr32 for legacy DIB consumers, keep original PNG for web apps
            var pngStream = new MemoryStream();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            encoder.Save(pngStream);
            pngStream.Position = 0;

            var opaque = new FormatConvertedBitmap(source, PixelFormats.Bgr32, null, 0);
            opaque.Freeze();

            var data = new DataObject();
            data.SetData("PNG", pngStream, autoConvert: false);
            data.SetImage(opaque);
            Clipboard.SetDataObject(data, copy: true);
        }
        catch
        {
            try { Clipboard.SetImage(source); } catch { }
        }
    }

    public static async Task OpenMiniTranslatorAsync(BitmapSource? imageToCopy, TranslateProvider provider)
    {
        if (imageToCopy != null)
            CopyImageReliable(imageToCopy);

        string url = provider switch
        {
            TranslateProvider.Gemini => "https://gemini.google.com/app",
            TranslateProvider.Papago => "https://papago.naver.com/?sk=auto&tk=ko",
            _ => "https://translate.google.com/?sl=auto&tl=ko&op=images"
        };

        string titleKeyword = provider switch
        {
            TranslateProvider.Gemini => "Gemini",
            TranslateProvider.Papago => "Papago",
            _ => "Google"
        };

        IntPtr existingHwnd = FindBrowserWindowByTitle(titleKeyword);
        bool reused = existingHwnd != IntPtr.Zero;

        if (reused)
        {
            if (IsIconic(existingHwnd)) ShowWindow(existingHwnd, SW_RESTORE);
            SetForegroundWindow(existingHwnd);
        }
        else
        {
            string? browserExe = FindChromiumBrowser();
            if (browserExe != null)
            {
                try
                {
                    string args = $"--app=\"{url}\" --window-size=480,740";
                    Process.Start(new ProcessStartInfo(browserExe, args) { UseShellExecute = false });
                }
                catch
                {
                    try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
                }
            }
            else
            {
                try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
            }
        }

        if (imageToCopy == null) return;

        // Wait for the window to be focused (short if reused, slightly longer if newly opened)
        if (reused)
        {
            await Task.Delay(260);
        }
        else
        {
            // Poll briefly until the newly launched window appears, then give Gemini input box time to focus
            for (int i = 0; i < 16; i++)
            {
                await Task.Delay(200);
                existingHwnd = FindBrowserWindowByTitle(titleKeyword);
                if (existingHwnd != IntPtr.Zero)
                {
                    await Task.Delay(900);
                    SetForegroundWindow(existingHwnd);
                    break;
                }
            }
        }

        // Auto-paste image (+ Korean translation prompt for Gemini!) so user only needs to press Enter
        SendCtrlV();

        if (provider == TranslateProvider.Gemini)
        {
            await Task.Delay(380);
            try
            {
                Clipboard.SetText("한국어로 번역해주세요.");
                await Task.Delay(60);
                SendCtrlV();
                await Task.Delay(140);
                // Restore image back to clipboard in case user wants to paste again manually
                CopyImageReliable(imageToCopy);
            }
            catch { }
        }
    }

    private static void SendCtrlV()
    {
        keybd_event(VK_CONTROL, 0, 0, UIntPtr.Zero);
        keybd_event(VK_V, 0, 0, UIntPtr.Zero);
        keybd_event(VK_V, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        keybd_event(VK_CONTROL, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    private static IntPtr FindBrowserWindowByTitle(string keyword)
    {
        IntPtr found = IntPtr.Zero;
        var sb = new StringBuilder(256);
        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            sb.Clear();
            if (GetWindowText(hWnd, sb, sb.Capacity) > 0)
            {
                string title = sb.ToString();
                if (title.Contains(keyword, StringComparison.OrdinalIgnoreCase) &&
                    !title.Contains("SiamSee", StringComparison.OrdinalIgnoreCase) &&
                    !title.Contains("샴씨", StringComparison.OrdinalIgnoreCase))
                {
                    found = hWnd;
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static string? FindChromiumBrowser()
    {
        string[] candidates =
        {
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe")
        };
        return candidates.FirstOrDefault(File.Exists);
    }
}
