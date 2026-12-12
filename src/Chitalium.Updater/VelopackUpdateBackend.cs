using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using Chitalium.Core;
using Microsoft.Extensions.Logging;
using Velopack;
using Velopack.Exceptions;
using Velopack.Locators;
using Velopack.Sources;
using VelopackUpdateManager = Velopack.UpdateManager;

namespace Chitalium.Updater;

/// <summary>Обновяване чрез Velopack с източник GitHub Releases.</summary>
public class VelopackUpdateBackend(GitHubReleaseClient github, ILogger<VelopackUpdateBackend> log) : IUpdateBackend
{
    public static string ChannelName(UpdateChannel channel) => channel == UpdateChannel.Beta ? "beta" : "stable";

    public bool IsInstalled
    {
        get
        {
            try
            {
                return VelopackLocator.IsCurrentSet && VelopackLocator.Current.CurrentlyInstalledVersion is not null;
            }
            catch
            {
                return false;
            }
        }
    }

    public SemVersion CurrentVersion
    {
        get
        {
            if (IsInstalled && SemVersion.TryParse(VelopackLocator.Current.CurrentlyInstalledVersion!.ToString(), out var installed))
                return installed;
            var info = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            return SemVersion.TryParse(info, out var v) ? v : new SemVersion(0, 0, 0);
        }
    }

    private static VelopackUpdateManager CreateManager(UpdateSettings s, UpdateChannel channel) =>
        new(new GithubSource(s.RepoUrl, s.AccessToken ?? "", channel == UpdateChannel.Beta),
            new UpdateOptions { ExplicitChannel = ChannelName(channel), AllowVersionDowngrade = false });

    public async Task<ReleaseInfo?> GetLatestAsync(UpdateSettings settings, UpdateChannel channel, CancellationToken ct)
    {
        if (!IsInstalled)
        {
            // Програмата е стартирана без инсталатор (напр. от папка): може само да извести за нова версия.
            var latest = await github.GetLatestAsync(settings, channel, ct);
            return latest is null
                ? null
                : new ReleaseInfo(latest.Version, channel)
                {
                    PublishedAt = latest.PublishedAt,
                    Notes = latest.Body,
                    Size = latest.TotalAssetSize,
                    PageUrl = latest.HtmlUrl,
                    CanInstall = false
                };
        }

        var mgr = CreateManager(settings, channel);
        var update = await mgr.CheckForUpdatesAsync();
        if (update is null) return null;
        var asset = update.TargetFullRelease;
        if (!SemVersion.TryParse(asset.Version.ToString(), out var version)) return null;

        var release = new ReleaseInfo(version, channel)
        {
            Notes = asset.NotesMarkdown,
            Size = update.DeltasToTarget is { Length: > 0 } deltas ? deltas.Sum(d => d.Size) : asset.Size,
            PageUrl = $"{settings.ReleasesUrl}/tag/v{version}",
            Native = update
        };

        try
        {
            // Дата на публикуване и описание – по възможност; липсата им не спира обновяването.
            var meta = (await github.GetReleasesAsync(settings, ct)).FirstOrDefault(r => r.Version == version);
            if (meta is not null)
                release = release with
                {
                    PublishedAt = meta.PublishedAt,
                    Notes = string.IsNullOrWhiteSpace(release.Notes) ? meta.Body : release.Notes,
                    PageUrl = meta.HtmlUrl ?? release.PageUrl
                };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogDebug(ex, "Допълнителните данни за версията не са налични");
        }
        return release;
    }

    public async Task DownloadAsync(UpdateSettings settings, ReleaseInfo release, IProgress<int> progress, CancellationToken ct)
    {
        var update = (UpdateInfo)(release.Native ?? throw new InvalidOperationException("Версията не може да се изтегли."));
        try
        {
            await CreateManager(settings, release.Channel).DownloadUpdatesAsync(update, progress.Report, ct);
        }
        catch (ChecksumFailedException ex)
        {
            throw new UpdateIntegrityException("Контролната сума на изтегления пакет не съвпада. Файлът е отхвърлен: " + ex.Message);
        }
    }

    public Task VerifyAsync(UpdateSettings settings, ReleaseInfo release, CancellationToken ct) =>
        VerifyDownloadedAsync((UpdateInfo)release.Native!, log, ct);

    /// <summary>
    /// Проверка на изтегления пакет – общата за програмата и за теста на реално обновяване в CI.
    /// Отхвърленият пакет се изтрива, иначе Velopack го намира на диска и не го изтегля отново.
    /// </summary>
    public static async Task VerifyDownloadedAsync(UpdateInfo update, ILogger log, CancellationToken ct)
    {
        var asset = update.TargetFullRelease;
        var packagesDir = VelopackLocator.Current.PackagesDir ?? "";
        var path = Path.Combine(packagesDir, asset.FileName);
        if (!File.Exists(path)) throw new UpdateIntegrityException("Изтегленият пакет не е намерен: " + asset.FileName);

        var deltas = update.BaseRelease is null
            ? []
            : update.DeltasToTarget.Select(d => new PackageIntegrity.Part(Path.Combine(packagesDir, d.FileName), d.SHA256, d.SHA1)).ToList();
        try
        {
            await PackageIntegrity.VerifyAsync(path, new PackageIntegrity.Part(path, asset.SHA256, asset.SHA1), deltas, ct, asset.Version.ToString());
            VerifySignature(path, log);
        }
        catch (UpdateIntegrityException)
        {
            TryDelete(path, log);
            throw;
        }
    }

    private static void TryDelete(string path, ILogger log)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Отхвърленият пакет не може да бъде изтрит: {Path}", path);
        }
    }

    /// <summary>
    /// Ако работещата програма е с цифров подпис, новата версия трябва да е валидно подписана от същия издател.
    /// При неподписано разпространение проверката се пропуска (остава проверката на контролната сума).
    /// </summary>
    private static void VerifySignature(string packagePath, ILogger log)
    {
        if (!OperatingSystem.IsWindows()) return;
        var currentExe = Environment.ProcessPath;
        if (currentExe is null || !Authenticode.IsValid(currentExe)) return;
        var currentSigner = Authenticode.GetSignerSubject(currentExe);

        var temp = Path.Combine(Path.GetTempPath(), $"chitalium-verify-{Guid.NewGuid():N}.exe");
        try
        {
            using (var zip = ZipFile.OpenRead(packagePath))
            {
                var exeName = Path.GetFileName(currentExe);
                var entry = zip.Entries.FirstOrDefault(e => e.FullName.StartsWith("lib/", StringComparison.OrdinalIgnoreCase)
                                                            && e.Name.Equals(exeName, StringComparison.OrdinalIgnoreCase))
                            ?? throw new UpdateIntegrityException("В пакета липсва изпълнимият файл на програмата.");
                entry.ExtractToFile(temp, true);
            }
            if (!Authenticode.IsValid(temp))
                throw new UpdateIntegrityException("Новата версия няма валиден цифров подпис, а инсталираната е подписана. Обновяването е отказано.");
            var signer = Authenticode.GetSignerSubject(temp);
            if (!string.Equals(signer, currentSigner, StringComparison.Ordinal))
                throw new UpdateIntegrityException($"Новата версия е подписана от друг издател ({signer}). Обновяването е отказано.");
            log.LogInformation("Цифровият подпис на пакета е валиден: {Signer}", signer);
        }
        finally
        {
            try
            {
                File.Delete(temp);
            }
            catch (IOException)
            {
            }
        }
    }

    public void ApplyOnExitAndRestart(UpdateSettings settings, ReleaseInfo release)
    {
        var update = (UpdateInfo)release.Native!;
        CreateManager(settings, release.Channel).WaitExitThenApplyUpdates(update.TargetFullRelease, silent: false, restart: true);
    }
}
