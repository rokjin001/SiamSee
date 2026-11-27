using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SiamCore;

/// <summary>
/// Registers SiamSee in HKCU\Software\Classes so it appears cleanly in Windows
/// "Open With (연결 프로그램)" and Default Apps for Images, PSD/PSB, and PDF without UAC.
/// </summary>
public static class FileAssociationHelper
{
    private static readonly string[] Extensions =
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".tif", ".tiff", ".ico",
        ".psd", ".psb", ".clip", ".lip"
    };

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    private const uint SHCNE_ASSOCCHANGED = 0x08000000;
    private const uint SHCNF_IDLIST = 0x0000;

    public static (bool Success, string Message) RegisterSiamSeeOpenWith()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
                return (false, "실행 파일 경로를 찾을 수 없습니다.");

            string exeName = Path.GetFileName(exePath); // SiamSee.exe
            string progId = "SiamSee.ImageViewer";

            // 1. Register ProgID
            using (var kProg = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{progId}"))
            {
                kProg.SetValue("", "샴씨 (SiamSee) 이미지 · PSD");
                using var kIcon = kProg.CreateSubKey("DefaultIcon");
                kIcon.SetValue("", $"\"{exePath}\",0");
                using var kCmd = kProg.CreateSubKey(@"shell\open\command");
                kCmd.SetValue("", $"\"{exePath}\" \"%1\"");
            }

            // 2. Register Applications\SiamSee.exe
            using (var kApp = Registry.CurrentUser.CreateSubKey($@"Software\Classes\Applications\{exeName}"))
            {
                kApp.SetValue("FriendlyAppName", "샴씨 (SiamSee)");
                using var kIcon = kApp.CreateSubKey("DefaultIcon");
                kIcon.SetValue("", $"\"{exePath}\",0");
                using var kCmd = kApp.CreateSubKey(@"shell\open\command");
                kCmd.SetValue("", $"\"{exePath}\" \"%1\"");
                using var kTypes = kApp.CreateSubKey("SupportedTypes");
                foreach (var ext in Extensions)
                    kTypes.SetValue(ext, "");
            }

            // 3. Add to each extension's OpenWithProgids
            foreach (var ext in Extensions)
            {
                using var kExt = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ext}\OpenWithProgids");
                kExt.SetValue(progId, "");
            }

            SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
            return (true, "Windows 연결 프로그램에 [샴씨 (SiamSee)]가 등록되었습니다!\n\n이제 이미지·PSD·CLIP 파일 우클릭 → [연결 프로그램] → [샴씨 (SiamSee)]를 선택하거나 '항상 이 앱 사용'으로 지정할 수 있어요.");
        }
        catch (Exception ex)
        {
            return (false, $"등록 중 오류가 발생했습니다: {ex.Message}");
        }
    }
}
