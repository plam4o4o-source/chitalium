using System.Net;
using System.Net.Sockets;
using Chitalium.Core;
using Chitalium.Services;
using Chitalium.Updater;

namespace Chitalium.Tests;

public class SemVersionTests
{
    [Theory]
    [InlineData("1.0.0", "1.0.1")]
    [InlineData("1.0.1", "1.1.0")]
    [InlineData("1.1.0", "2.0.0")]
    [InlineData("1.9.0", "1.10.0")]
    [InlineData("1.1.0-beta.1", "1.1.0")]
    [InlineData("1.1.0-beta.2", "1.1.0-beta.10")]
    [InlineData("1.1.0-alpha", "1.1.0-beta")]
    [InlineData("1.1.0-beta", "1.1.0-beta.1")]
    public void Ordering_FollowsSemanticVersioning(string lower, string higher)
    {
        Assert.True(SemVersion.Parse(lower) < SemVersion.Parse(higher));
        Assert.True(SemVersion.Parse(higher) > SemVersion.Parse(lower));
    }

    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("1.2.3+build.5", "1.2.3")]
    [InlineData("1.2", "1.2.0")]
    [InlineData("2.0.0-beta.1", "2.0.0-beta.1")]
    public void Parse_AcceptsCommonForms(string text, string expected) => Assert.Equal(expected, SemVersion.Parse(text).ToString());

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("1")]
    [InlineData("1.x.0")]
    [InlineData("1.0.0-")]
    public void Parse_RejectsInvalid(string text) => Assert.False(SemVersion.TryParse(text, out _));
}

public class UpdateCheckTests
{
    private static UpdateManager Manager(TestEnvironment env)
    {
        var m = env.Get<UpdateManager>();
        m.RetryDelays = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero];
        return m;
    }

    [Fact]
    public async Task NewerStableVersion_IsOffered()
    {
        using var env = new TestEnvironment();
        env.Backend.Published[UpdateChannel.Stable] = "1.1.0";
        var m = Manager(env);

        var result = await m.CheckAsync(manual: true);

        Assert.True(result.Success);
        Assert.Equal("1.1.0", result.Release!.Version.ToString());
        Assert.Equal(UpdateState.Available, m.State);
        Assert.Equal("1.1.0", await m.GetLastAvailableVersionAsync());
        Assert.Equal(env.Clock.Now, await m.GetLastCheckAsync());
        Assert.Contains(await m.GetHistoryAsync(), h => h.Status == UpdateHistoryStatus.Checked && h.ToVersion == "1.1.0");
    }

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("0.9.5")]
    public async Task SameOrOlderVersion_IsNeverOffered(string published)
    {
        using var env = new TestEnvironment();
        env.Backend.Published[UpdateChannel.Stable] = published;
        var m = Manager(env);

        var result = await m.CheckAsync(true);

        Assert.True(result.Success);
        Assert.False(result.HasUpdate);
        Assert.Equal(UpdateState.UpToDate, m.State);
    }

    [Fact]
    public async Task StableChannel_IgnoresBetaReleases()
    {
        using var env = new TestEnvironment();
        env.Backend.Published[UpdateChannel.Stable] = "1.0.0";
        env.Backend.Published[UpdateChannel.Beta] = "1.1.0-beta.1";
        var m = Manager(env);

        Assert.False((await m.CheckAsync(true)).HasUpdate);
    }

    [Fact]
    public async Task BetaChannel_OffersNewestOfBetaAndStable()
    {
        using var env = new TestEnvironment();
        var m = Manager(env);
        await m.SaveSettingsAsync(await m.GetSettingsAsync() with { Channel = UpdateChannel.Beta });

        env.Backend.Published[UpdateChannel.Stable] = "1.0.1";
        env.Backend.Published[UpdateChannel.Beta] = "1.1.0-beta.2";
        var r1 = await m.CheckAsync(true);
        Assert.Equal("1.1.0-beta.2", r1.Release!.Version.ToString());
        Assert.True(r1.Release.Version.IsPrerelease);

        // Излязла е стабилна 1.1.0 – тя е по-нова от 1.1.0-beta.2 и трябва да се предложи.
        env.Backend.Published[UpdateChannel.Stable] = "1.1.0";
        Assert.Equal("1.1.0", (await m.CheckAsync(true)).Release!.Version.ToString());
    }

    [Fact]
    public async Task BetaUser_IsNotDowngradedWhenSwitchingBackToStable()
    {
        using var env = new TestEnvironment(appVersion: "1.1.0-beta.3");
        env.Backend.Published[UpdateChannel.Stable] = "1.0.5";
        var m = Manager(env);
        Assert.False((await m.CheckAsync(true)).HasUpdate);
    }

    [Fact]
    public async Task NoInternet_ReportsFriendlyErrorWithoutThrowing()
    {
        using var env = new TestEnvironment();
        env.Backend.Published[UpdateChannel.Stable] = "1.1.0";
        for (var i = 0; i < 5; i++) env.Backend.CheckFailures.Enqueue(new HttpRequestException("Няма мрежа", new SocketException()));
        var m = Manager(env);

        var result = await m.CheckAsync(true);

        Assert.False(result.Success);
        Assert.Contains("интернет", result.Error);
        Assert.Equal(UpdateState.Error, m.State);
        Assert.Null(await m.GetLastCheckAsync());
    }

    [Fact]
    public async Task TemporaryNetworkError_IsRetried()
    {
        using var env = new TestEnvironment();
        env.Backend.Published[UpdateChannel.Stable] = "1.2.0";
        env.Backend.CheckFailures.Enqueue(new HttpRequestException("Timeout", null, HttpStatusCode.GatewayTimeout));
        var m = Manager(env);

        var result = await m.CheckAsync(manual: false);

        Assert.True(result.Success);
        Assert.Equal("1.2.0", result.Release!.Version.ToString());
    }

    [Fact]
    public async Task NotFound_ExplainsRepositoryOrTokenProblem()
    {
        using var env = new TestEnvironment();
        env.Backend.CheckFailures.Enqueue(new HttpRequestException("404", null, HttpStatusCode.NotFound));
        var result = await Manager(env).CheckAsync(true);
        Assert.Contains("хранилището", result.Error);
    }

    [Fact]
    public async Task Settings_AreStoredAndTokenIsProtected()
    {
        using var env = new TestEnvironment();
        var m = Manager(env);
        var defaults = await m.GetSettingsAsync();
        Assert.Equal("chitalium-releases", defaults.Repo);
        Assert.Equal(UpdateChannel.Stable, defaults.Channel);
        Assert.Equal(6, defaults.IntervalHours);
        Assert.True(defaults.AutoCheck);

        await m.SaveSettingsAsync(defaults with { Owner = "my-org", AccessToken = "secret-token", IntervalHours = 12 });

        var raw = await env.Get<SettingsService>().GetAsync(SettingKeys.UpdateToken);
        Assert.NotEqual("secret-token", raw);
        var loaded = await m.GetSettingsAsync();
        Assert.Equal("my-org", loaded.Owner);
        Assert.Equal("https://github.com/my-org/chitalium-releases", loaded.RepoUrl);
        Assert.Equal("secret-token", loaded.AccessToken);
        Assert.Equal(12, loaded.IntervalHours);

        env.Backend.Published[UpdateChannel.Stable] = "1.0.0";
        await m.CheckAsync(true);
        Assert.Equal("my-org", env.Backend.LastSettings!.Owner);
    }

    [Fact]
    public async Task AutomaticCycle_NotifiesAndDownloadsWhenEnabled()
    {
        using var env = new TestEnvironment();
        env.Backend.Published[UpdateChannel.Stable] = "1.1.0";
        var m = Manager(env);
        ReleaseInfo? notified = null;
        m.UpdateFound += r => notified = r;

        await m.RunAutomaticCycleAsync(await m.GetSettingsAsync());
        Assert.Equal("1.1.0", notified!.Version.ToString());
        Assert.Equal(UpdateState.Available, m.State);
        Assert.Equal(0, env.Backend.DownloadCalls);

        // Същата версия не се обявява повторно при следващата периодична проверка.
        notified = null;
        await m.RunAutomaticCycleAsync(await m.GetSettingsAsync());
        Assert.Null(notified);

        var s = await m.GetSettingsAsync() with { AutoDownload = true };
        await m.RunAutomaticCycleAsync(s);
        Assert.Equal(UpdateState.ReadyToInstall, m.State);
        Assert.NotNull(notified);
    }

    [Fact]
    public async Task PortableCopy_IsNotifiedButCannotInstall()
    {
        using var env = new TestEnvironment();
        env.Backend.IsInstalled = false;
        env.Backend.Published[UpdateChannel.Stable] = "1.1.0";
        var m = Manager(env);

        var result = await m.CheckAsync(true);
        Assert.False(result.Release!.CanInstall);
        Assert.False(await m.DownloadAsync());
        Assert.Equal(0, env.Backend.DownloadCalls);
    }
}

public class UpdateDownloadAndInstallTests
{
    private static async Task<UpdateManager> WithAvailableAsync(TestEnvironment env, string version = "1.1.0")
    {
        env.Backend.Published[UpdateChannel.Stable] = version;
        var m = env.Get<UpdateManager>();
        m.RetryDelays = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero];
        await m.CheckAsync(true);
        return m;
    }

    [Fact]
    public async Task Download_ReportsProgressAndBecomesReady()
    {
        using var env = new TestEnvironment();
        var m = await WithAvailableAsync(env);
        var progress = new List<int>();
        m.Changed += () => progress.Add(m.Progress);

        Assert.True(await m.DownloadAsync());

        Assert.Equal(UpdateState.ReadyToInstall, m.State);
        Assert.Equal(100, m.Progress);
        Assert.Contains(await m.GetHistoryAsync(), h => h.Status == UpdateHistoryStatus.Downloaded);
    }

    /// <summary>Закъсняло съобщение за напредък не връща лентата назад, след като пакетът е изтеглен и проверен.</summary>
    [Fact]
    public async Task LateProgress_DoesNotOverwriteFinishedDownload()
    {
        using var env = new TestEnvironment();
        var m = await WithAvailableAsync(env);
        Assert.True(await m.DownloadAsync());

        for (var i = 0; i < 20; i++) env.Backend.LastProgress!.Report(50);
        await Task.Delay(300);

        Assert.Equal(100, m.Progress);
        Assert.Equal(UpdateState.ReadyToInstall, m.State);
    }

    [Fact]
    public async Task Download_SurvivesTemporaryNetworkErrors()
    {
        using var env = new TestEnvironment();
        var m = await WithAvailableAsync(env);
        env.Backend.DownloadFailures.Enqueue(new IOException("Връзката е прекъсната"));
        env.Backend.DownloadFailures.Enqueue(new HttpRequestException("Временно", new SocketException()));

        Assert.True(await m.DownloadAsync());
        Assert.Equal(3, env.Backend.DownloadCalls);
        Assert.Equal(UpdateState.ReadyToInstall, m.State);
    }

    [Fact]
    public async Task Download_GivesUpAfterPersistentErrors_AndRemainsAvailable()
    {
        using var env = new TestEnvironment();
        var m = await WithAvailableAsync(env);
        for (var i = 0; i < 10; i++) env.Backend.DownloadFailures.Enqueue(new IOException("Няма връзка"));

        Assert.False(await m.DownloadAsync());
        Assert.Equal(5, env.Backend.DownloadCalls); // първи опит + 4 повторни
        Assert.Equal(UpdateState.Available, m.State);
        Assert.NotNull(m.LastError);
    }

    [Fact]
    public async Task ChecksumMismatch_IsNotRetried_AndPackageIsRejected()
    {
        using var env = new TestEnvironment();
        var m = await WithAvailableAsync(env);
        env.Backend.DownloadFailures.Enqueue(new UpdateIntegrityException("Контролната сума не съвпада"));

        Assert.False(await m.DownloadAsync());
        Assert.Equal(1, env.Backend.DownloadCalls);
        Assert.Contains("Контролната сума", m.LastError);
        Assert.Contains(await m.GetHistoryAsync(), h => h.Status == UpdateHistoryStatus.Failed);
    }

    [Fact]
    public async Task InvalidSignature_BlocksInstallation()
    {
        using var env = new TestEnvironment();
        var m = await WithAvailableAsync(env);
        env.Backend.VerifyFailure = new UpdateIntegrityException("Невалиден цифров подпис");

        Assert.False(await m.DownloadAsync());
        Assert.NotEqual(UpdateState.ReadyToInstall, m.State);
        var (ok, _) = await m.PrepareInstallAsync(() => Task.FromResult(true));
        Assert.False(ok);
        Assert.Null(env.Backend.Applied);
    }

    [Fact]
    public async Task PackageChangedAfterDownload_IsNotInstalled_AndCanBeDownloadedAgain()
    {
        using var env = new TestEnvironment();
        var m = await WithAvailableAsync(env);
        Assert.True(await m.DownloadAsync());
        env.Backend.VerifyFailure = new UpdateIntegrityException("SHA-256 не съвпада");
        var (ok, error) = await m.PrepareInstallAsync(() => Task.FromResult(true));
        Assert.False(ok);
        Assert.Contains("SHA-256", error);
        Assert.Null(env.Backend.Applied);
        Assert.Equal(UpdateState.Available, m.State);

        env.Backend.VerifyFailure = null;
        Assert.True(await m.DownloadAsync());
        Assert.True((await m.PrepareInstallAsync(() => Task.FromResult(true))).Ok);
    }

    [Fact]
    public async Task Install_BacksUpDatabaseBeforeApplying()
    {
        using var env = new TestEnvironment();
        await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        var m = await WithAvailableAsync(env);
        await m.DownloadAsync();

        var (ok, error) = await m.PrepareInstallAsync(() => Task.FromResult(true));

        Assert.True(ok, error);
        Assert.Equal("1.1.0", env.Backend.Applied!.Version.ToString());
        var backup = Assert.Single(env.Get<BackupService>().List(), b => b.Manifest.Reason == BackupReasons.PreUpdate);
        Assert.Equal(backup.FilePath, await m.GetPendingBackupAsync());
        Assert.Equal("1.1.0", await env.Get<SettingsService>().GetAsync(SettingKeys.UpdatePendingVersion));
    }

    [Fact]
    public async Task Install_IsPostponedWhenAppCannotCloseSafely()
    {
        using var env = new TestEnvironment();
        var m = await WithAvailableAsync(env);
        await m.DownloadAsync();

        var (ok, error) = await m.PrepareInstallAsync(() => Task.FromResult(false));

        Assert.False(ok);
        Assert.Contains("незавършена", error);
        Assert.Null(env.Backend.Applied);
        Assert.Equal(UpdateState.ReadyToInstall, m.State);
    }

    [Fact]
    public async Task Install_IsRefusedWhenDatabaseIsCorrupted()
    {
        using var env = new TestEnvironment();
        var m = await WithAvailableAsync(env);
        await m.DownloadAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        await using (var fs = new FileStream(env.Paths.DatabaseFile, FileMode.Open, FileAccess.Write))
        {
            fs.Seek(4096, SeekOrigin.Begin); // нулираме страници с данни след заглавието на файла
            fs.Write(new byte[Math.Min(4096 * 4, (int)fs.Length - 4096)]);
        }

        var (ok, _) = await m.PrepareInstallAsync(() => Task.FromResult(true));

        Assert.False(ok);
        Assert.Null(env.Backend.Applied);
        Assert.Null(await env.Get<SettingsService>().GetAsync(SettingKeys.UpdatePendingVersion));
    }

    [Fact]
    public async Task ApplyFailure_ClearsPendingState_AndKeepsData()
    {
        using var env = new TestEnvironment();
        await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Incoming));
        var m = await WithAvailableAsync(env);
        await m.DownloadAsync();
        env.Backend.ApplyFailure = new InvalidOperationException("Update.exe не е намерен");

        var (ok, error) = await m.PrepareInstallAsync(() => Task.FromResult(true));

        Assert.False(ok);
        Assert.Contains("Update.exe", error);
        Assert.Null(await env.Get<SettingsService>().GetAsync(SettingKeys.UpdatePendingVersion));
        Assert.Single(await env.Get<DocumentService>().SearchAsync(new DocumentFilter()));
        Assert.Contains(await m.GetHistoryAsync(), h => h.Status == UpdateHistoryStatus.Failed);
    }
}

public class UpdateRecoveryTests
{
    /// <summary>Симулира рестартиране на програмата след прилагане на обновяването.</summary>
    private static async Task<UpdateManager> PrepareAndRestartAsync(TestEnvironment env, string newVersion, string versionAfterRestart)
    {
        env.Backend.Published[UpdateChannel.Stable] = newVersion;
        var m = env.Get<UpdateManager>();
        await m.CheckAsync(true);
        await m.DownloadAsync();
        var (ok, error) = await m.PrepareInstallAsync(() => Task.FromResult(true));
        Assert.True(ok, error);
        env.Backend.Current = SemVersion.Parse(versionAfterRestart);
        return m;
    }

    [Fact]
    public async Task SuccessfulUpdate_IsRecordedInHistory()
    {
        using var env = new TestEnvironment();
        var m = await PrepareAndRestartAsync(env, "1.1.0", "1.1.0");

        var entry = await m.CompletePendingAsync();

        Assert.Equal(UpdateHistoryStatus.Installed, entry!.Status);
        Assert.Equal("1.0.0", entry.FromVersion);
        Assert.Equal("1.1.0", entry.ToVersion);
        Assert.Null(await m.CompletePendingAsync()); // отчита се само веднъж
    }

    [Fact]
    public async Task UpdateThatDidNotApply_IsReportedAsFailed()
    {
        using var env = new TestEnvironment();
        var m = await PrepareAndRestartAsync(env, "1.1.0", "1.0.0");

        var entry = await m.CompletePendingAsync();

        Assert.Equal(UpdateHistoryStatus.Failed, entry!.Status);
        Assert.Contains("1.0.0", entry.Message);
    }

    [Fact]
    public async Task FailedMigrationAfterUpdate_RestoresBackupAndRecordsRollback()
    {
        using var env = new TestEnvironment();
        var docs = env.Get<DocumentService>();
        await docs.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, "Данни преди обновяването"));
        var m = await PrepareAndRestartAsync(env, "2.0.0", "2.0.0");

        // Новата версия стартира, миграцията се проваля -> базата се възстановява от копието.
        await using (var db = env.Get<Chitalium.Data.IDbFactory>().Create())
            await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlRawAsync(db.Database, "DELETE FROM __EFMigrationsHistory;");
        var ex = await Assert.ThrowsAsync<DatabaseUpgradeException>(() => env.Get<DatabaseInitializer>().InitializeAsync());
        Assert.True(ex.Restored);

        var entry = await m.CompletePendingAsync(databaseRolledBack: true);

        Assert.Equal(UpdateHistoryStatus.RolledBack, entry!.Status);
        Assert.Equal("Данни преди обновяването", Assert.Single(await docs.SearchAsync(new DocumentFilter())).Subject);
    }

    [Fact]
    public async Task PreUpdateBackup_CanBeRestoredManually()
    {
        using var env = new TestEnvironment();
        var docs = env.Get<DocumentService>();
        await docs.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, "Оригинал"));
        var m = await PrepareAndRestartAsync(env, "1.1.0", "1.1.0");
        var backupFile = await m.GetPendingBackupAsync();

        await docs.RegisterAsync(env.NewDoc(DocumentDirection.Incoming, "Въведен след обновяването"));
        await env.Get<BackupService>().RestoreAsync(backupFile!);

        Assert.Equal("Оригинал", Assert.Single(await docs.SearchAsync(new DocumentFilter())).Subject);
    }
}

public class GitHubReleaseClientTests
{
    private sealed class StubHandler(HttpStatusCode code, string json) : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Last = request;
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(json) });
        }
    }

    private const string Json = """
    [
      {"tag_name":"v1.2.0-beta.1","prerelease":true,"draft":false,"published_at":"2026-12-10T10:00:00Z","body":"Тестова","html_url":"u3","assets":[]},
      {"tag_name":"v1.1.0","prerelease":false,"draft":false,"published_at":"2026-12-01T10:00:00Z","body":"Нови функции","html_url":"u2",
       "assets":[{"name":"Chitalium-1.1.0-full.nupkg","size":12345678},{"name":"Chitalium-win-Setup.exe","size":999}]},
      {"tag_name":"v1.3.0","prerelease":false,"draft":true,"published_at":null,"body":"Чернова","html_url":"u4","assets":[]},
      {"tag_name":"v1.0.1","prerelease":false,"draft":false,"published_at":"2026-11-01T10:00:00Z","body":"Корекции","html_url":"u1","assets":[]},
      {"tag_name":"latest","prerelease":false,"draft":false,"published_at":"2026-11-01T10:00:00Z","body":"","html_url":"u0","assets":[]}
    ]
    """;

    [Fact]
    public async Task Latest_PerChannel_IgnoresDraftsAndInvalidTags()
    {
        var handler = new StubHandler(HttpStatusCode.OK, Json);
        var client = new GitHubReleaseClient(new HttpClient(handler));
        var settings = new UpdateSettings { Owner = "org" };

        var stable = await client.GetLatestAsync(settings, UpdateChannel.Stable, default);
        var beta = await client.GetLatestAsync(settings, UpdateChannel.Beta, default);

        Assert.Equal("1.1.0", stable!.Version.ToString());
        Assert.Equal(12345678, stable.TotalAssetSize);
        Assert.Equal("Нови функции", stable.Body);
        Assert.Equal("1.2.0-beta.1", beta!.Version.ToString());
        Assert.Equal("https://api.github.com/repos/org/chitalium-releases/releases?per_page=30", handler.Last!.RequestUri!.ToString());
        Assert.Null(handler.Last.Headers.Authorization);
    }

    [Fact]
    public async Task Token_IsSentOnlyWhenConfigured()
    {
        var handler = new StubHandler(HttpStatusCode.OK, "[]");
        var client = new GitHubReleaseClient(new HttpClient(handler));
        await client.GetLatestAsync(new UpdateSettings { AccessToken = "abc" }, UpdateChannel.Stable, default);
        Assert.Equal("Bearer abc", handler.Last!.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task HttpError_IsSurfacedWithStatusCode()
    {
        var client = new GitHubReleaseClient(new HttpClient(new StubHandler(HttpStatusCode.NotFound, "{}")));
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetReleasesAsync(new UpdateSettings(), default));
        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
        Assert.False(UpdateManager.IsTransient(ex));
        Assert.True(UpdateManager.IsTransient(new HttpRequestException("x", null, HttpStatusCode.ServiceUnavailable)));
    }
}
