using Chitalium.Core;
using Chitalium.Services;

namespace Chitalium.Tests;

public class BackupMirrorTests
{
    private static string NewFolder() => Path.Combine(Path.GetTempPath(), "chitalium-mirror-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task NotConfigured_DoesNothing()
    {
        using var env = new TestEnvironment();
        Assert.Null(await env.Get<BackupMirrorService>().SyncAsync());
        Assert.False((await env.Get<BackupMirrorService>().GetStatusAsync()).Configured);
    }

    [Fact]
    public async Task Sync_CopiesBackupsAndAttachments_OnlyOnce_AndVerifies()
    {
        using var env = new TestEnvironment();
        var folder = NewFolder();
        try
        {
            var paths = env.Get<IAppPaths>();
            Directory.CreateDirectory(Path.Combine(paths.AttachmentsDir, "2026"));
            File.WriteAllText(Path.Combine(paths.AttachmentsDir, "2026", "scan.pdf"), "PDF");
            await env.Get<BackupService>().CreateAsync(includeAttachments: false);

            var mirror = env.Get<BackupMirrorService>();
            await mirror.SetFolderAsync(folder, 10);
            var r = await mirror.SyncAsync();

            Assert.NotNull(r);
            Assert.Equal(1, r.BackupsCopied);
            Assert.Equal(1, r.AttachmentsCopied);
            var target = Path.Combine(folder, BackupMirrorService.FolderName);
            Assert.Single(Directory.GetFiles(Path.Combine(target, "Backups"), "*.zip"));
            Assert.Equal("PDF", File.ReadAllText(Path.Combine(target, "Attachments", "2026", "scan.pdf")));
            Assert.True(File.Exists(Path.Combine(target, "ПРОЧЕТИ.txt")));
            Assert.Empty(Directory.GetFiles(target, "*.partial", SearchOption.AllDirectories));

            var again = await mirror.SyncAsync();
            Assert.Equal(0, again!.BackupsCopied + again.AttachmentsCopied);

            var status = await mirror.GetStatusAsync();
            Assert.True(status.Configured);
            Assert.Null(status.LastError);
            Assert.Equal(env.Clock.Now, status.LastSuccess);
            Assert.False(status.Overdue);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Sync_KeepsManualCopies_AndLimitsAutomaticOnes()
    {
        using var env = new TestEnvironment();
        var folder = NewFolder();
        try
        {
            var backups = env.Get<BackupService>();
            await backups.CreateAsync(false); // ръчно
            for (var i = 0; i < 5; i++)
            {
                env.Clock.Now = env.Clock.Now.AddMinutes(1);
                await backups.CreateInternalAsync(BackupReasons.Auto, false);
            }
            var mirror = env.Get<BackupMirrorService>();
            await mirror.SetFolderAsync(folder, 3);
            await mirror.SyncAsync();

            var files = Directory.GetFiles(Path.Combine(folder, BackupMirrorService.FolderName, "Backups")).Select(Path.GetFileName).ToList();
            Assert.Equal(4, files.Count);
            Assert.Single(files, f => f!.Contains("-manual"));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task FolderInsideDataFolder_IsRejected()
    {
        using var env = new TestEnvironment();
        var inside = Path.Combine(env.Get<IAppPaths>().Root, "Mirror");
        await Assert.ThrowsAsync<ValidationException>(() => env.Get<BackupMirrorService>().SetFolderAsync(inside, 10));
    }

    [Fact]
    public async Task OverdueAfterSevenDays()
    {
        using var env = new TestEnvironment();
        var folder = NewFolder();
        try
        {
            var mirror = env.Get<BackupMirrorService>();
            await mirror.SetFolderAsync(folder, 10);
            await mirror.SyncAsync();
            env.Clock.Now = env.Clock.Now.AddDays(8);
            Assert.True((await mirror.GetStatusAsync()).Overdue);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }
}
