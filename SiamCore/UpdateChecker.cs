using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace SiamCore;

public sealed record UpdateCheckResult(
    bool Success,
    bool HasUpdate,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseNotes,
    string DownloadUrl,
    string AssetFileName = "",
    string? ErrorMessage = null);

public static class UpdateChecker
{
    public const string CurrentVersion = "1.0.10";
    // Default GitHub repo (owner/repo)
    public const string DefaultGitHubRepo = "rokjin001/SiamSee";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(5)
    };

    static UpdateChecker()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("SiamSee-Updater/1.0");
        Http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public static async Task<UpdateCheckResult> CheckLatestAsync(string? ownerRepo)
    {
        if (string.IsNullOrWhiteSpace(ownerRepo) || !ownerRepo.Contains('/'))
        {
            return new UpdateCheckResult(false, false, CurrentVersion, CurrentVersion, "", "", "",
                "GitHub 저장소가 설정되지 않았습니다.");
        }

        string cleanRepo = ownerRepo.Trim().Trim('/');
        string apiUrl = $"https://api.github.com/repos/{cleanRepo}/releases/latest";

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var resp = await Http.GetAsync(apiUrl, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(false, false, CurrentVersion, CurrentVersion, "", "", "",
                    $"GitHub 릴리즈를 불러오지 못했습니다. (HTTP {(int)resp.StatusCode})");
            }

            string json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string tag = root.TryGetProperty("tag_name", out var t) ? (t.GetString() ?? "1.0.0") : "1.0.0";
            string latestVer = tag.TrimStart('v', 'V');
            string body = root.TryGetProperty("body", out var b) ? (b.GetString() ?? "") : "";
            string htmlUrl = root.TryGetProperty("html_url", out var h) ? (h.GetString() ?? $"https://github.com/{cleanRepo}/releases/latest") : "";

            // Prefer direct .exe asset first, then .zip asset (both support automatic in-place self-update!)
            string downloadUrl = htmlUrl;
            string assetName = "";
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                string? exeUrl = null, exeName = null;
                string? zipUrl = null, zipName = null;
                foreach (var asset in assets.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var n) ? (n.GetString() ?? "") : "";
                    string url = asset.TryGetProperty("browser_download_url", out var dl) ? (dl.GetString() ?? "") : "";
                    if (string.IsNullOrEmpty(url)) continue;

                    if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && exeUrl == null)
                    {
                        exeUrl = url; exeName = name;
                    }
                    else if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && zipUrl == null)
                    {
                        zipUrl = url; zipName = name;
                    }
                }
                if (exeUrl != null) { downloadUrl = exeUrl; assetName = exeName!; }
                else if (zipUrl != null) { downloadUrl = zipUrl; assetName = zipName!; }
            }

            bool hasUpdate = CompareVersions(latestVer, CurrentVersion) > 0;
            return new UpdateCheckResult(true, hasUpdate, CurrentVersion, latestVer, body, downloadUrl, assetName);
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(false, false, CurrentVersion, CurrentVersion, "", "", "",
                $"네트워크 연결을 확인해주세요.\n({ex.Message})");
        }
    }

    /// <summary>
    /// Downloads the new SiamSee.exe (directly or from a release .zip), prepares an in-place swap script,
    /// and launches it so the app replaces itself and automatically restarts!
    /// </summary>
    public static async Task<(bool Success, string? Error)> DownloadAndApplySelfUpdateAsync(
        UpdateCheckResult info,
        IProgress<(double Percent, string StatusText)> progress,
        CancellationToken ct)
    {
        string? currentExe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(currentExe) || !File.Exists(currentExe))
            return (false, "현재 실행 파일 경로를 확인할 수 없습니다.");

        if (!info.AssetFileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            !info.AssetFileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "릴리즈에 .exe 또는 .zip 파일이 첨부되어 있지 않습니다.");
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"SiamSeeUpdate_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            string downloadPath = Path.Combine(tempDir, info.AssetFileName);
            progress.Report((0, "업데이트 서버에 연결 중..."));

            using (var resp = await Http.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                long totalBytes = resp.Content.Headers.ContentLength ?? -1;
                await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var dst = new FileStream(downloadPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                byte[] buf = new byte[81920];
                long readTotal = 0;
                int read;
                while ((read = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
                    readTotal += read;
                    if (totalBytes > 0)
                    {
                        double pct = Math.Min(95.0, (double)readTotal / totalBytes * 95.0);
                        progress.Report((pct, $"다운로드 중... {Math.Round(readTotal * 100.0 / totalBytes)}% ({readTotal / 1048576.0:F1} / {totalBytes / 1048576.0:F1} MB)"));
                    }
                    else
                    {
                        progress.Report((50, $"다운로드 중... ({readTotal / 1048576.0:F1} MB)"));
                    }
                }
            }

            string newExePath = downloadPath;
            if (downloadPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                progress.Report((96, "새 실행 파일 압축 해제 중..."));
                string extractedExe = Path.Combine(tempDir, "SiamSee_new.exe");
                bool found = false;
                using (var zip = ZipFile.OpenRead(downloadPath))
                {
                    foreach (var entry in zip.Entries)
                    {
                        if (entry.Name.Equals("SiamSee.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            entry.ExtractToFile(extractedExe, overwrite: true);
                            found = true;
                            break;
                        }
                    }
                }
                if (!found) return (false, "다운로드한 ZIP 안에서 SiamSee.exe를 찾지 못했습니다.");
                newExePath = extractedExe;
            }

            progress.Report((100, "업데이트 적용 및 재시작 중... 🐾"));

            // Create silent self-replacing batch script that waits for SiamSee.exe to exit, swaps EXE, and relaunches
            string batPath = Path.Combine(tempDir, "apply_update.cmd");
            int pid = Environment.ProcessId;
            string script =
                "@echo off\r\n" +
                "chcp 65001 >nul\r\n" +
                ":waitproc\r\n" +
                $"tasklist /FI \"PID eq {pid}\" 2>nul | find \"{pid}\" >nul\r\n" +
                "if not errorlevel 1 (\r\n" +
                "  timeout /t 1 /nobreak >nul\r\n" +
                "  goto waitproc\r\n" +
                ")\r\n" +
                ":retry\r\n" +
                $"move /Y \"{newExePath}\" \"{currentExe}\" >nul 2>&1\r\n" +
                "if errorlevel 1 (\r\n" +
                "  timeout /t 1 /nobreak >nul\r\n" +
                "  goto retry\r\n" +
                ")\r\n" +
                $"start \"\" \"{currentExe}\"\r\n" +
                $"rmdir /S /Q \"{tempDir}\" >nul 2>&1\r\n";

            await File.WriteAllTextAsync(batPath, script, new UTF8Encoding(false), ct).ConfigureAwait(false);

            Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"\"{batPath}\"\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            });

            return (true, null);
        }
        catch (OperationCanceledException)
        {
            try { Directory.Delete(tempDir, true); } catch { }
            return (false, "업데이트가 취소되었습니다.");
        }
        catch (Exception ex)
        {
            try { Directory.Delete(tempDir, true); } catch { }
            return (false, $"업데이트 적용 실패: {ex.Message}");
        }
    }

    private static int CompareVersions(string a, string b)
    {
        if (Version.TryParse(NormalizeVer(a), out var va) && Version.TryParse(NormalizeVer(b), out var vb))
            return va.CompareTo(vb);
        return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeVer(string v)
    {
        var parts = v.Split('-', '+')[0].Split('.');
        return parts.Length switch
        {
            1 => $"{parts[0]}.0.0",
            2 => $"{parts[0]}.{parts[1]}.0",
            _ => string.Join('.', parts.Take(3))
        };
    }
}
