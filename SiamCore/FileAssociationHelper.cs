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

            // 4. Register Windows Explorer cascading right-click context menu (샴씨)
            RegisterExplorerContextMenuInternal(exePath);

            SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
            return (true,
                "Windows 연결 프로그램 및 탐색기 우클릭 [샴씨] 메뉴가 등록되었습니다! 🐾\n\n" +
                "• 이미지·PSD·CLIP 파일을 1개 또는 여러 개 선택 후 우클릭하면 [샴씨] 하위 메뉴가 표시됩니다.\n" +
                "  (Windows 11에서는 '추가 옵션 표시' 메뉴 안에 표시됩니다)\n" +
                "• [연결 프로그램] → [샴씨 (SiamSee)]로 기본 앱 지정도 가능합니다.");
        }
        catch (Exception ex)
        {
            return (false, $"등록 중 오류가 발생했습니다: {ex.Message}");
        }
    }

    private static readonly string[] ContextMenuRoots =
    {
        @"Software\Classes\SystemFileAssociations\image\shell\SiamSeeMenu",
        @"Software\Classes\SystemFileAssociations\.psd\shell\SiamSeeMenu",
        @"Software\Classes\SystemFileAssociations\.psb\shell\SiamSeeMenu",
        @"Software\Classes\SystemFileAssociations\.clip\shell\SiamSeeMenu",
        @"Software\Classes\SystemFileAssociations\.lip\shell\SiamSeeMenu",
        @"Software\Classes\SystemFileAssociations\.webp\shell\SiamSeeMenu"
    };

    private static readonly (string Key, string Label, string Arg)[] SubMenuCommands =
    {
        ("01_View",     "샴씨로 보기",          "--view"),
        ("02_Decorate", "샴씨 꾸미기로 보기",    "--decorate"),
        ("03_Batch",    "이미지 일괄편집하기",   "--batch"),
        ("04_Rotate",   "이미지 회전하기",       "--rotate"),
        ("05_Convert",  "이미지 포맷 변환하기",  "--convert"),
        ("06_Resize",   "이미지 크기 변경하기",  "--resize")
    };

    private static void RegisterExplorerContextMenuInternal(string exePath)
    {
        string iconVal = $"\"{exePath}\",0";
        foreach (string rootPath in ContextMenuRoots)
        {
            using var kRoot = Registry.CurrentUser.CreateSubKey(rootPath);
            kRoot.SetValue("MUIVerb", "샴씨");
            kRoot.SetValue("Icon", iconVal);
            kRoot.SetValue("SubCommands", "");
            kRoot.SetValue("MultiSelectModel", "Player");

            foreach (var (key, label, arg) in SubMenuCommands)
            {
                using var kSub = kRoot.CreateSubKey($@"shell\{key}");
                kSub.SetValue("MUIVerb", label);
                kSub.SetValue("Icon", iconVal);
                kSub.SetValue("MultiSelectModel", "Player");
                using var kCmd = kSub.CreateSubKey("command");
                kCmd.SetValue("", $"\"{exePath}\" {arg} \"%1\"");
            }
        }
    }

    public static (bool Success, string Message) UnregisterExplorerContextMenu()
    {
        try
        {
            foreach (string rootPath in ContextMenuRoots)
            {
                try { Registry.CurrentUser.DeleteSubKeyTree(rootPath, throwOnMissingSubKey: false); }
                catch { }
            }
            SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
            return (true, "Windows 탐색기 우클릭 [샴씨] 메뉴가 제거되었습니다.");
        }
        catch (Exception ex)
        {
            return (false, $"메뉴 제거 중 오류: {ex.Message}");
        }
    }

    /// <summary>
    /// Auto-heals Windows Open With &amp; Explorer right-click menu paths on startup
    /// if the previously registered SiamSee.exe was moved or its parent folder was renamed.
    /// Does nothing if SiamSee was never registered.
    /// </summary>
    public static bool RepairRegistrationIfMoved()
    {
        try
        {
            string? currentExe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(currentExe) || !File.Exists(currentExe))
                return false;

            bool repaired = false;

            // 1. Check Open With registration (ProgID)
            string? regOpenWithExe = ExtractExeFromRegistryCommand(@"Software\Classes\SiamSee.ImageViewer\shell\open\command");
            if (!string.IsNullOrEmpty(regOpenWithExe) &&
                !File.Exists(regOpenWithExe) &&
                !regOpenWithExe.Equals(currentExe, StringComparison.OrdinalIgnoreCase))
            {
                string exeName = Path.GetFileName(currentExe);
                string progId = "SiamSee.ImageViewer";

                using (var kProg = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{progId}"))
                {
                    kProg.SetValue("", "샴씨 (SiamSee) 이미지 · PSD");
                    using var kIcon = kProg.CreateSubKey("DefaultIcon");
                    kIcon.SetValue("", $"\"{currentExe}\",0");
                    using var kCmd = kProg.CreateSubKey(@"shell\open\command");
                    kCmd.SetValue("", $"\"{currentExe}\" \"%1\"");
                }

                using (var kApp = Registry.CurrentUser.CreateSubKey($@"Software\Classes\Applications\{exeName}"))
                {
                    kApp.SetValue("FriendlyAppName", "샴씨 (SiamSee)");
                    using var kIcon = kApp.CreateSubKey("DefaultIcon");
                    kIcon.SetValue("", $"\"{currentExe}\",0");
                    using var kCmd = kApp.CreateSubKey(@"shell\open\command");
                    kCmd.SetValue("", $"\"{currentExe}\" \"%1\"");
                    using var kTypes = kApp.CreateSubKey("SupportedTypes");
                    foreach (var ext in Extensions)
                        kTypes.SetValue(ext, "");
                }

                repaired = true;
            }

            // 2. Check Explorer cascading right-click menu registration
            string? regMenuExe = ExtractExeFromRegistryCommand(@"Software\Classes\SystemFileAssociations\image\shell\SiamSeeMenu\shell\01_View\command");
            if (!string.IsNullOrEmpty(regMenuExe) &&
                !File.Exists(regMenuExe) &&
                !regMenuExe.Equals(currentExe, StringComparison.OrdinalIgnoreCase))
            {
                RegisterExplorerContextMenuInternal(currentExe);
                repaired = true;
            }

            if (repaired)
                SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);

            return repaired;
        }
        catch
        {
            return false;
        }
    }

    private static string? ExtractExeFromRegistryCommand(string subKeyPath)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(subKeyPath);
            string? cmd = k?.GetValue("") as string;
            if (string.IsNullOrWhiteSpace(cmd)) return null;

            cmd = cmd.Trim();
            if (cmd.StartsWith('"'))
            {
                int endQuote = cmd.IndexOf('"', 1);
                if (endQuote > 1) return cmd[1..endQuote];
            }
            int space = cmd.IndexOf(' ');
            return space > 0 ? cmd[..space] : cmd;
        }
        catch
        {
            return null;
        }
    }
}
