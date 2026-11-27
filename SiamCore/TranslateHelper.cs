using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;

namespace SiamCore;

public enum TranslateProvider
{
    Gemini,
    Papago,
    GoogleTranslate
}

/// <summary>
/// Opens Gemini / Papago / Google Translate in a compact floating mini-window (Edge/Chrome --app mode)
/// without requiring any API key, after copying the target image/crop to the Windows Clipboard.
/// </summary>
public static class TranslateHelper
{
    public static void OpenMiniTranslator(BitmapSource? imageToCopy, TranslateProvider provider)
    {
        if (imageToCopy != null)
        {
            try { Clipboard.SetImage(imageToCopy); } catch { }
        }

        string url = provider switch
        {
            TranslateProvider.Gemini => "https://gemini.google.com/app",
            TranslateProvider.Papago => "https://papago.naver.com/?sk=auto&tk=ko",
            _ => "https://translate.google.com/?sl=auto&tl=ko&op=images"
        };

        string? browserExe = FindChromiumBrowser();
        if (browserExe != null)
        {
            try
            {
                string args = $"--app=\"{url}\" --window-size=480,740";
                Process.Start(new ProcessStartInfo(browserExe, args) { UseShellExecute = false });
                return;
            }
            catch { }
        }

        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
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
