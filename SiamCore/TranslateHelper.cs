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
/// Native Win32 PNG + CF_DIB clipboard writer (100% compatible with Chromium/Gemini/Discord/Photoshop)
/// and single-instance mini-window translator using SendInput(KEYEVENTF_UNICODE) so the clipboard image
/// is NEVER overwritten when typing the Korean translation prompt.
/// </summary>
public static class TranslateHelper
{
    private const int SW_RESTORE = 9;
    private const uint CF_DIB = 8;
    private const uint GMEM_MOVEABLE = 0x0002;
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_V = 0x56;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public INPUTUNION u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public MOUSEINPUT mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr hWndNewOwner);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string lpszFormat);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalUnlock(IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalFree(IntPtr hMem);

    /// <summary>
    /// Writes native Win32 "PNG" + "CF_DIB" directly to the Windows Clipboard via GlobalAlloc/SetClipboardData.
    /// Works 100% reliably in Chrome, Edge, Gemini, Papago, Discord, KakaoTalk, Photoshop, and Paint.
    /// </summary>
    public static void CopyImageReliable(BitmapSource source)
    {
        try
        {
            // 1. Encode raw PNG bytes (for Chrome/Edge/Gemini/Discord)
            byte[] pngBytes;
            using (var ms = new MemoryStream())
            {
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(source));
                enc.Save(ms);
                pngBytes = ms.ToArray();
            }

            // 2. Encode CF_DIB bytes (BMP file minus 14-byte BITMAPFILEHEADER, for Photoshop/Paint/KakaoTalk)
            byte[] dibBytes;
            using (var ms = new MemoryStream())
            {
                var opaque = new FormatConvertedBitmap(source, PixelFormats.Bgr32, null, 0);
                opaque.Freeze();
                var bmpEnc = new BmpBitmapEncoder();
                bmpEnc.Frames.Add(BitmapFrame.Create(opaque));
                bmpEnc.Save(ms);
                byte[] fullBmp = ms.ToArray();
                dibBytes = new byte[Math.Max(0, fullBmp.Length - 14)];
                Buffer.BlockCopy(fullBmp, 14, dibBytes, 0, dibBytes.Length);
            }

            // 3. Write both formats natively via Win32 Clipboard API
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (OpenClipboard(IntPtr.Zero))
                {
                    try
                    {
                        EmptyClipboard();
                        uint cfPng = RegisterClipboardFormat("PNG");
                        SetClipboardBytes(cfPng, pngBytes);
                        if (dibBytes.Length > 0)
                            SetClipboardBytes(CF_DIB, dibBytes);
                        return;
                    }
                    finally
                    {
                        CloseClipboard();
                    }
                }
                Thread.Sleep(25);
            }
        }
        catch { }

        // Fallback
        try { Clipboard.SetImage(source); } catch { }
    }

    private static void SetClipboardBytes(uint format, byte[] data)
    {
        IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)data.Length);
        if (hGlobal == IntPtr.Zero) return;
        IntPtr ptr = GlobalLock(hGlobal);
        if (ptr == IntPtr.Zero)
        {
            GlobalFree(hGlobal);
            return;
        }
        try
        {
            Marshal.Copy(data, 0, ptr, data.Length);
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }

        if (SetClipboardData(format, hGlobal) == IntPtr.Zero)
            GlobalFree(hGlobal);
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

        if (reused)
        {
            await Task.Delay(250);
        }
        else
        {
            for (int i = 0; i < 18; i++)
            {
                await Task.Delay(200);
                existingHwnd = FindBrowserWindowByTitle(titleKeyword);
                if (existingHwnd != IntPtr.Zero)
                {
                    await Task.Delay(1100);
                    SetForegroundWindow(existingHwnd);
                    break;
                }
            }
        }

        // Paste native PNG image (clipboard is NEVER overwritten!)
        SendCtrlV();

        // Type Korean prompt via KEYEVENTF_UNICODE directly — clipboard image remains 100% intact!
        if (provider == TranslateProvider.Gemini)
        {
            await Task.Delay(450);
            SendUnicodeText("한국어로 번역해주세요.");
        }
    }

    private static void SendCtrlV()
    {
        var inputs = new INPUT[4];
        inputs[0] = new INPUT { type = INPUT_KEYBOARD, u = new INPUTUNION { ki = new KEYBDINPUT { wVk = VK_CONTROL } } };
        inputs[1] = new INPUT { type = INPUT_KEYBOARD, u = new INPUTUNION { ki = new KEYBDINPUT { wVk = VK_V } } };
        inputs[2] = new INPUT { type = INPUT_KEYBOARD, u = new INPUTUNION { ki = new KEYBDINPUT { wVk = VK_V, dwFlags = KEYEVENTF_KEYUP } } };
        inputs[3] = new INPUT { type = INPUT_KEYBOARD, u = new INPUTUNION { ki = new KEYBDINPUT { wVk = VK_CONTROL, dwFlags = KEYEVENTF_KEYUP } } };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private static void SendUnicodeText(string text)
    {
        var inputs = new INPUT[text.Length * 2];
        int idx = 0;
        foreach (char ch in text)
        {
            inputs[idx++] = new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new INPUTUNION { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE } }
            };
            inputs[idx++] = new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new INPUTUNION { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } }
            };
        }
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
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
        // Prefer Google Chrome first (most reliable Gemini login & clipboard paste), fallback to Edge
        string[] candidates =
        {
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe"),
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe"
        };
        return candidates.FirstOrDefault(File.Exists);
    }
}
