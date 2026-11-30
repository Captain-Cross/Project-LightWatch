// File: Project-LightWatch-App/src/LightWatch.Core/Network/UpdateCheckerService.cs
// Purpose: Zero-telemetry read-only GitHub Releases update checker with ETag caching
//          and SemVer prerelease comparison (e.g., 0.2.5-beta-1 < 0.2.5-beta-2 < 1.0.0).

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LightWatch.Core.Network;

public sealed record UpdateCheckResult(
    bool UpdateAvailable,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseUrl,
    string ReleaseName);

public sealed class UpdateCheckerService
{
    public const string CurrentAppVersion = "0.2.5-beta-1";
    private const string LatestReleaseApiUrl = "https://api.github.com/repos/Captain-Cross/Project-LightWatch/releases/latest";
    private const string ReleasesPageUrl = "https://github.com/Captain-Cross/Project-LightWatch/releases";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private string? _lastEtag;

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("Project-LightWatch", "0.2.5"));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            if (!string.IsNullOrWhiteSpace(_lastEtag))
            {
                req.Headers.TryAddWithoutValidation("If-None-Match", _lastEtag);
            }

            using HttpResponseMessage res = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (res.StatusCode == HttpStatusCode.NotModified || res.StatusCode == HttpStatusCode.NotFound || !res.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(false, CurrentAppVersion, CurrentAppVersion, ReleasesPageUrl, string.Empty);
            }

            if (res.Headers.ETag != null) _lastEtag = res.Headers.ETag.Tag;

            string json = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);

            string tag = doc.RootElement.TryGetProperty("tag_name", out JsonElement t) ? (t.GetString() ?? string.Empty) : string.Empty;
            string htmlUrl = doc.RootElement.TryGetProperty("html_url", out JsonElement u) ? (u.GetString() ?? ReleasesPageUrl) : ReleasesPageUrl;
            string name = doc.RootElement.TryGetProperty("name", out JsonElement n) ? (n.GetString() ?? tag) : tag;

            bool newer = IsRemoteVersionNewer(CurrentAppVersion, tag);
            return new UpdateCheckResult(newer, CurrentAppVersion, tag.TrimStart('v', 'V'), htmlUrl, name);
        }
        catch
        {
            return new UpdateCheckResult(false, CurrentAppVersion, CurrentAppVersion, ReleasesPageUrl, string.Empty);
        }
    }

    public static bool IsRemoteVersionNewer(string currentRaw, string remoteRaw)
    {
        if (string.IsNullOrWhiteSpace(remoteRaw)) return false;

        (Version Core, string Pre) cur = SplitSemVer(currentRaw);
        (Version Core, string Pre) rem = SplitSemVer(remoteRaw);

        int coreCmp = rem.Core.CompareTo(cur.Core);
        if (coreCmp != 0) return coreCmp > 0;

        // Same numeric core (e.g., 0.2.5): stable release > prerelease, beta-2 > beta-1
        if (string.IsNullOrEmpty(cur.Pre) && string.IsNullOrEmpty(rem.Pre)) return false;
        if (!string.IsNullOrEmpty(cur.Pre) && string.IsNullOrEmpty(rem.Pre)) return true;
        if (string.IsNullOrEmpty(cur.Pre) && !string.IsNullOrEmpty(rem.Pre)) return false;

        return string.Compare(rem.Pre, cur.Pre, StringComparison.OrdinalIgnoreCase) > 0;
    }

    private static (Version Core, string Pre) SplitSemVer(string raw)
    {
        string trimmed = raw.Trim().TrimStart('v', 'V');
        int dash = trimmed.IndexOf('-');
        string corePart = dash >= 0 ? trimmed[..dash] : trimmed;
        string prePart = dash >= 0 ? trimmed[(dash + 1)..] : string.Empty;
        Version core = Version.TryParse(corePart, out Version? v) ? v : new Version(0, 0, 0);
        return (core, prePart);
    }
}