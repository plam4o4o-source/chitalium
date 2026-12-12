using System.Net.Http.Headers;
using System.Text.Json;
using Chitalium.Core;

namespace Chitalium.Updater;

public record GitHubRelease(SemVersion Version, bool Prerelease, DateTime? PublishedAt, string? Body, string? HtmlUrl, long TotalAssetSize);

/// <summary>
/// Чете публикуваните версии от GitHub Releases API. Токен се изпраща само ако потребителят го е въвел
/// в настройките – в програмата няма вграден таен ключ.
/// </summary>
public class GitHubReleaseClient(HttpClient http)
{
    public string ApiBase { get; set; } = "https://api.github.com";

    public async Task<List<GitHubRelease>> GetReleasesAsync(UpdateSettings settings, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{ApiBase}/repos/{settings.Owner}/{settings.Repo}/releases?per_page=30");
        req.Headers.UserAgent.Add(new ProductInfoHeaderValue("Chitalium-Updater", "1.0"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        if (!string.IsNullOrWhiteSpace(settings.AccessToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.AccessToken);

        using var resp = await http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"GitHub върна {(int)resp.StatusCode}.", null, resp.StatusCode);

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var list = new List<GitHubRelease>();
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            if (r.TryGetProperty("draft", out var draft) && draft.GetBoolean()) continue;
            if (!SemVersion.TryParse(r.GetProperty("tag_name").GetString(), out var version)) continue;
            long size = 0;
            if (r.TryGetProperty("assets", out var assets))
                foreach (var a in assets.EnumerateArray())
                    if (a.GetProperty("name").GetString() is { } name && name.EndsWith("-full.nupkg", StringComparison.OrdinalIgnoreCase))
                        size = a.GetProperty("size").GetInt64();
            list.Add(new GitHubRelease(
                version,
                r.GetProperty("prerelease").GetBoolean(),
                r.TryGetProperty("published_at", out var p) && p.ValueKind == JsonValueKind.String ? p.GetDateTime().ToLocalTime() : null,
                r.TryGetProperty("body", out var b) ? b.GetString() : null,
                r.TryGetProperty("html_url", out var u) ? u.GetString() : null,
                size));
        }
        return list;
    }

    /// <summary>Най-новата версия в канала: stable – само стабилни публикации, beta – само предварителни.</summary>
    public async Task<GitHubRelease?> GetLatestAsync(UpdateSettings settings, UpdateChannel channel, CancellationToken ct)
    {
        var releases = await GetReleasesAsync(settings, ct);
        return releases
            .Where(r => channel == UpdateChannel.Beta ? r.Prerelease : !r.Prerelease && !r.Version.IsPrerelease)
            .OrderByDescending(r => r.Version)
            .FirstOrDefault();
    }
}
