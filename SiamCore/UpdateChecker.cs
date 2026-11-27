using System.Net.Http;
using System.Text.Json;

namespace SiamCore;

public sealed record UpdateCheckResult(
    bool Success,
    bool HasUpdate,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseNotes,
    string DownloadUrl,
    string? ErrorMessage = null);

public static class UpdateChecker
{
    public const string CurrentVersion = "1.0.1";
    // Default GitHub repo (owner/repo) — user can also change this in Settings
    public const string DefaultGitHubRepo = "rokjin001/SiamSee";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(8)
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
            return new UpdateCheckResult(false, false, CurrentVersion, CurrentVersion, "", "",
                "GitHub 저장소가 아직 설정되지 않았습니다.\n[설정 → GitHub 업데이트 저장소 설정]에서 '아이디/저장소명'을 입력해주세요.");
        }

        string cleanRepo = ownerRepo.Trim().Trim('/');
        string apiUrl = $"https://api.github.com/repos/{cleanRepo}/releases/latest";

        try
        {
            using var resp = await Http.GetAsync(apiUrl).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(false, false, CurrentVersion, CurrentVersion, "", "",
                    $"GitHub 릴리즈를 불러오지 못했습니다. (HTTP {(int)resp.StatusCode})\n저장소 주소와 릴리즈 등록 여부를 확인해주세요.");
            }

            string json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string tag = root.TryGetProperty("tag_name", out var t) ? (t.GetString() ?? "1.0.0") : "1.0.0";
            string latestVer = tag.TrimStart('v', 'V');
            string body = root.TryGetProperty("body", out var b) ? (b.GetString() ?? "") : "";
            string htmlUrl = root.TryGetProperty("html_url", out var h) ? (h.GetString() ?? $"https://github.com/{cleanRepo}/releases/latest") : "";

            // Prefer direct .zip asset download URL if present
            string downloadUrl = htmlUrl;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var n) ? (n.GetString() ?? "") : "";
                    if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                        asset.TryGetProperty("browser_download_url", out var dl) &&
                        dl.GetString() is { Length: > 0 } url)
                    {
                        downloadUrl = url;
                        break;
                    }
                }
            }

            bool hasUpdate = CompareVersions(latestVer, CurrentVersion) > 0;
            return new UpdateCheckResult(true, hasUpdate, CurrentVersion, latestVer, body, downloadUrl);
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(false, false, CurrentVersion, CurrentVersion, "", "",
                $"네트워크 연결을 확인해주세요.\n({ex.Message})");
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
