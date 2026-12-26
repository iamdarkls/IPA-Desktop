using System.IO.Compression;
using Xunit;

namespace IpaDesktop.Tests;

public sealed class Release150Tests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ResumingUsesThePartialOnceAndDoesNotRepeatPurchase()
    {
        using var root = new TempFolder();
        var path = Path.Combine(root.Path, "test.ipa");
        var control = new DownloadControl();
        var tool = new PausingTool(path);
        var running = control.RunAsync(tool, ["download", "--purchase", "-o", path], path, Token);
        await tool.Started.Task.WaitAsync(Token);
        control.ObservePartial(true);
        control.Toggle();
        Assert.True(control.Paused);
        Assert.False(running.IsCompleted);
        control.Toggle();
        await running.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(2, tool.Calls);
        Assert.False(control.CanPause);
    }

    sealed class PausingTool(string path) : IAppToolClient
    {
        public int Calls;
        public TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<Result> RunAsync(string[] args, CancellationToken ct, bool publish)
        {
            if (++Calls == 1)
            {
                Assert.Contains("--purchase", args);
                await File.WriteAllTextAsync(path + ".tmp", "partial", ct);
                Started.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            Assert.DoesNotContain("--purchase", args);
            Assert.Equal(path, args[^1]);
            Assert.Equal("partial", await File.ReadAllTextAsync(path + ".tmp", ct));
            return new Result { Code = 0 };
        }
    }

    [Fact]
    public void DownloadRequiresValidArchiveAndMatchingIdentity()
    {
        using var root = new TempFolder();
        var item = new DownloadItem { ID = "123" };
        using (var job = new DownloadWorkspace(root.Path))
        {
            var path = Path.Combine(job.Folder, "file.ipa");
            Assert.Throws<IOException>(() => DownloadWorkspace.Validate(path, item, Token));
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                using (var writer = new StreamWriter(zip.CreateEntry("Payload/Test.app/Info.plist").Open()))
                    writer.Write("<plist><dict><key>CFBundleIdentifier</key><string>com.test</string></dict></plist>");
                using var metadata = new StreamWriter(zip.CreateEntry("iTunesMetadata.plist").Open());
                metadata.Write("<plist><dict><key>itemId</key><integer>456</integer></dict></plist>");
            }
            Assert.Throws<InvalidDataException>(() => DownloadWorkspace.Validate(path, item, Token));
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
            {
                zip.GetEntry("Payload/Test.app/Info.plist")!.Delete();
                zip.CreateEntry("Payload/Test.app/Info.plist");
                zip.GetEntry("iTunesMetadata.plist")!.Delete();
                using var metadata = new StreamWriter(zip.CreateEntry("iTunesMetadata.plist").Open());
                metadata.Write("<plist><dict><key>softwareVersionBundleId</key><string>com.test</string></dict></plist>");
            }
            Assert.Throws<InvalidDataException>(() => DownloadWorkspace.Validate(path, item, Token));
            File.WriteAllText(path, "broken");
            Assert.Throws<InvalidDataException>(() => DownloadWorkspace.Validate(path, item, Token));
        }
        Assert.Empty(Directory.GetFileSystemEntries(root.Path));
        Assert.Throws<IOException>(() => DownloadWorkspace.EnsureSpace(root.Path, long.MaxValue));
    }

    [Fact]
    public async Task CompatibleVersionRequiresConfirmedMinimumAndPlatform()
    {
        var tool = new VersionTool();
        var versions = new AppVersions(tool);
        var found = await AppVersions.FindCompatibleAsync(versions, "123", "16.0.0", Token);
        Assert.Equal("200", found.ID);
        Assert.Equal(2, tool.Calls.Count);
        await Assert.ThrowsAsync<InvalidOperationException>(() => AppVersions.FindCompatibleAsync(versions, "123", "15.7", Token));
    }

    [Fact]
    public async Task CachedMetadataSurvivesRestartWithoutSavingAccount()
    {
        using var root = new TempFolder();
        var path = Path.Combine(root.Path, "test.ipa");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using var metadata = new StreamWriter(zip.CreateEntry("iTunesMetadata.plist").Open());
            metadata.Write("<plist><dict><key>itemId</key><integer>456</integer><key>appleId</key><string>owner@example.org</string></dict></plist>");
        }
        var apps = new LocalAppRepository(root.Path, root.Path);
        Assert.Equal("456", Assert.Single(await apps.ListAsync(Token)).AppStoreID);
        var cache = Path.Combine(root.Path, "ipa-metadata-v1.json");
        Assert.DoesNotContain("owner@example.org", await File.ReadAllTextAsync(cache, Token));
        var restarted = new LocalAppRepository(root.Path, root.Path);
        Assert.Equal("owner@example.org", Assert.Single(await restarted.ListAsync(Token)).AppleAccount);
        File.Delete(path);
        Assert.Empty(await restarted.ListAsync(Token));
        Assert.DoesNotContain("test.ipa", await File.ReadAllTextAsync(cache, Token));
    }

    [Fact]
    public void CleanupOnlyRemovesAbandonedWorkspaces()
    {
        using var root = new TempFolder();
        var stale = Directory.CreateDirectory(Path.Combine(root.Path, ".ipa-job-" + Guid.NewGuid().ToString("N")));
        File.WriteAllText(Path.Combine(stale.FullName, ".active"), "");
        using var active = new DownloadWorkspace(root.Path);
        Directory.SetLastWriteTimeUtc(active.Folder, DateTime.UtcNow.AddDays(-2));
        Directory.SetLastWriteTimeUtc(stale.FullName, DateTime.UtcNow.AddDays(-2));
        var other = Path.Combine(root.Path, "unrelated.tmp");
        File.WriteAllText(other, "keep");
        DownloadWorkspace.Cleanup(root.Path);
        Assert.True(File.Exists(other));
        Assert.True(Directory.Exists(active.Folder));
        Assert.False(Directory.Exists(stale.FullName));
    }

    [Fact]
    public void BackupRoundTripPreservesLocalPathsAndUnrelatedSets()
    {
        using var root = new TempFolder();
        var settings = new SettingsStore(root.Path);
        var store = new AppSetStore(root.Path, root.Path);
        settings.Settings.ProxyUrl = "http://private.invalid";
        settings.Settings.Current = "installed-engine";
        settings.Settings.SoundsEnabled = false;
        store.SaveApps("First", [new AppRow { ID = "123", Name = "App" }]);
        var json = JsonCodec.Serialize(WorkspaceBackup.Create(settings.Settings, store));
        Assert.DoesNotContain("private.invalid", json);
        Assert.DoesNotContain("installed-engine", json);
        store.SaveApps("Other", [new AppRow { ID = "789", Name = "Other" }]);
        settings.Settings.SoundsEnabled = true;
        WorkspaceBackup.Parse(json).Restore(settings, store);
        Assert.False(new SettingsStore(root.Path).Settings.SoundsEnabled);
        Assert.Equal("installed-engine", settings.Settings.Current);
        Assert.Equal(2, store.Load().Count);
        Assert.Throws<InvalidDataException>(() => WorkspaceBackup.Parse("{}"));
        Assert.Equal(FailureCode.Storage, ErrorLocalizer.Describe("Read-only file system").Code);
    }
}
