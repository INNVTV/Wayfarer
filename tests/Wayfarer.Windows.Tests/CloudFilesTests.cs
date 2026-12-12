using System.Security.Cryptography;
using Wayfarer.Core;
using Wayfarer.Core.Config;
using Wayfarer.Core.Remote;
using Wayfarer.Core.State;
using Wayfarer.Core.Sync;
using Wayfarer.Windows.CloudFiles;
using Xunit.Abstractions;

namespace Wayfarer.Windows.Tests;

/// <summary>
/// Exercises the real Windows Cloud Files API against an in-memory container.
/// Runs only on Windows (CI and the developer's PC).
/// </summary>
public sealed class CloudFilesTests : IDisposable
{
    readonly ITestOutputHelper _out;
    readonly string _pairId = "test" + Guid.NewGuid().ToString("N")[..8];
    readonly string _root;
    readonly InMemoryRemoteStore _remote = new();
    readonly InMemoryStateStore _state = new();
    readonly CloudFilesReplica _local;
    readonly SyncRootConnection _connection;
    readonly SyncEngine _engine;
    readonly List<string> _warnings = new();

    public CloudFilesTests(ITestOutputHelper output)
    {
        _out = output;
        _root = Path.Combine(TestBase, "wayfarer-cf-" + _pairId);
        Directory.CreateDirectory(_root);
        SyncRoots.Register(_pairId, _root, "Wayfarer test", @"%SystemRoot%\system32\imageres.dll,-1043");
        _local = new CloudFilesReplica(_root) { Warning = (p, e) => { lock (_warnings) _warnings.Add(p + ": " + e.Message); } };
        _connection = new SyncRootConnection(_root, _remote);
        _engine = new SyncEngine(_local, _remote, _state, new SyncOptions { MachineName = "PC" });
    }

    public void Dispose()
    {
        foreach (var w in _warnings) _out.WriteLine("warning: " + w);
        _connection.Dispose();
        _local.Dispose();
        try { CloudFilesReplica.Detach(_root); } catch { }
        try { SyncRoots.Unregister(_pairId); } catch { }
        try { Directory.Delete(_root, true); } catch { }
    }

    /// <summary>Outside AppData, because Wayfarer refuses to sync system folders.</summary>
    static string TestBase => Environment.GetEnvironmentVariable("RUNNER_TEMP") is { Length: > 0 } t
        ? t : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "WayfarerTests");

    string P(string rel) => Path.Combine(_root, rel.Replace('/', '\\'));

    async Task<SyncReport> Sync()
    {
        var report = await _engine.RunPassAsync(true, false, default);
        for (var i = 0; i < 4 && report.FollowUp; i++) report = await _engine.RunPassAsync(true, false, default);
        await _local.SettleAsync(null, _engine.GetBase, default);
        foreach (var issue in report.Issues) _out.WriteLine($"issue: {issue.Path}: {issue.Message}");
        return report;
    }

    PlaceholderInfo? Info(string rel)
    {
        using var handle = Cf.Open(P(rel), write: false);
        return Cf.GetInfo(handle);
    }

    bool OnDisk(string rel) => Info(rel) is { } i && i.OnDiskDataSize >= new FileInfo(P(rel)).Length;

    static async Task WaitFor(Func<bool> condition, string what)
    {
        for (var i = 0; i < 300; i++)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail("Timed out waiting for " + what);
    }

    [Fact]
    public async Task Remote_files_appear_as_online_only_and_download_on_open()
    {
        var big = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 1234);
        _remote.PutBytes("videos/big.bin", big);
        _remote.PutText("notes/hello.txt", "hello from the cloud", new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc).Ticks);

        var report = await Sync();

        Assert.Empty(report.Issues);
        Assert.Equal(0, _remote.DownloadCalls);
        var file = new FileInfo(P("videos/big.bin"));
        Assert.Equal(big.Length, file.Length);
        var info = Info("videos/big.bin");
        Assert.NotNull(info);
        Assert.True(info!.InSync);
        Assert.Equal(0, info.OnDiskDataSize);
        Assert.Equal(new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc), File.GetLastWriteTimeUtc(P("notes/hello.txt")));
        var enumerated = new DirectoryInfo(P("videos")).EnumerateFiles().Single().Attributes;
        _out.WriteLine($"attributes: enumerated=0x{(int)enumerated:X} direct=0x{(int)File.GetAttributes(file.FullName):X}");
        Assert.True(_local.Scan().Files["videos/big.bin"].IsOnlineOnly, "scan should see the file as online-only");
        Assert.NotNull(Info("videos"));
        Assert.True(Info("videos")!.InSync);

        // A second pass changes nothing and still downloads nothing.
        var again = await Sync();
        Assert.False(again.AnyChange);
        Assert.Equal(0, _remote.DownloadCalls);

        // Opening the file downloads it through the fetch callback.
        Assert.Equal("hello from the cloud", File.ReadAllText(P("notes/hello.txt")));
        Assert.Equal(big, File.ReadAllBytes(file.FullName));
        Assert.True(_connection.FetchCount >= 2);
        Assert.True(OnDisk("videos/big.bin"));

        // Downloading on open is not a local edit.
        var after = await Sync();
        Assert.False(after.AnyChange);
        Assert.Equal(0, _remote.UploadCalls);
    }

    [Fact]
    public async Task Local_files_upload_and_show_as_synced()
    {
        Directory.CreateDirectory(P("docs/inner"));
        File.WriteAllText(P("docs/inner/a.txt"), "local");

        var report = await Sync();

        Assert.Equal(1, report.Uploaded);
        Assert.Equal("local", _remote.ReadText("docs/inner/a.txt"));
        Assert.True(Info("docs/inner/a.txt")!.InSync);
        Assert.True(Info("docs")!.InSync);
        Assert.Empty(_warnings);

        File.WriteAllText(P("docs/inner/a.txt"), "local, edited");
        // Rewriting a file either clears its in-sync mark or makes it an ordinary file again; both show as pending.
        Assert.True(Info("docs/inner/a.txt") is null or { InSync: false });
        report = await Sync();
        Assert.Equal(1, report.Uploaded);
        Assert.Equal("local, edited", _remote.ReadText("docs/inner/a.txt"));
        Assert.True(Info("docs/inner/a.txt")!.InSync);
    }

    [Fact]
    public async Task Remote_changes_update_online_only_and_downloaded_files()
    {
        _remote.PutText("cold.txt", "v1");
        _remote.PutText("warm.txt", "v1");
        await Sync();
        Assert.Equal("v1", File.ReadAllText(P("warm.txt"))); // downloads warm.txt
        var downloads = _remote.DownloadCalls;

        _remote.PutText("cold.txt", "version two");
        _remote.PutText("warm.txt", "version two");
        var report = await Sync();

        Assert.Empty(report.Issues);
        Assert.Equal(downloads + 1, _remote.DownloadCalls); // only the downloaded file is fetched again
        Assert.Equal(0, Info("cold.txt")!.OnDiskDataSize);
        Assert.Equal("version two".Length, new FileInfo(P("cold.txt")).Length);
        Assert.Equal("version two", File.ReadAllText(P("warm.txt")));
        Assert.Equal("version two", File.ReadAllText(P("cold.txt")));
        Assert.True(Info("warm.txt")!.InSync);

        _remote.Remove("cold.txt");
        _remote.Remove("warm.txt");
        await Sync();
        Assert.False(File.Exists(P("cold.txt")));
        Assert.False(File.Exists(P("warm.txt")));
    }

    [Fact]
    public async Task Moving_an_online_only_file_copies_it_in_the_container_without_downloading()
    {
        _remote.PutText("old/name.txt", "payload");
        await Sync();
        Directory.CreateDirectory(P("new"));

        File.Move(P("old/name.txt"), P("new/renamed.txt"));
        var report = await Sync();

        Assert.Empty(report.Issues);
        Assert.Equal(1, _remote.CopyCalls);
        Assert.Equal(0, _remote.DownloadCalls);
        Assert.False(_remote.Exists("old/name.txt"));
        Assert.Equal("payload", _remote.ReadText("new/renamed.txt"));
        Assert.True(Info("new/renamed.txt")!.InSync);
        Assert.Equal("payload", File.ReadAllText(P("new/renamed.txt")));
        Assert.Empty(_warnings);
    }

    [Fact]
    public async Task Deleting_an_online_only_file_deletes_the_blob()
    {
        _remote.PutText("gone.txt", "x");
        _remote.PutText("stay.txt", "x");
        await Sync();

        File.Delete(P("gone.txt"));
        var report = await Sync();

        Assert.Equal(1, report.DeletedRemote);
        Assert.False(_remote.Exists("gone.txt"));
        Assert.Equal(0, _remote.DownloadCalls);
    }

    [Fact]
    public async Task Pin_downloads_and_free_up_space_releases()
    {
        _remote.PutBytes("set/a.bin", RandomNumberGenerator.GetBytes(200_000));
        _remote.PutBytes("set/b.bin", RandomNumberGenerator.GetBytes(50_000));
        await Sync();
        Assert.False(OnDisk("set/a.bin"));

        _local.SetPinned("set", true);
        await Sync();
        await WaitFor(() => OnDisk("set/a.bin") && OnDisk("set/b.bin"), "pinned files to download");

        // A file that arrives later in a pinned folder is downloaded too.
        _remote.PutBytes("set/late.bin", RandomNumberGenerator.GetBytes(10_000));
        await Sync();
        await Sync();
        await WaitFor(() => OnDisk("set/late.bin"), "new file in pinned folder to download");

        _local.SetPinned("set", false);
        await Sync();
        await WaitFor(() => !OnDisk("set/a.bin") && !OnDisk("set/b.bin"), "files to be freed");
        Assert.True(_remote.Exists("set/a.bin"));
        Assert.Equal(200_000, new FileInfo(P("set/a.bin")).Length);

        // Not yet uploaded data is never dropped.
        File.WriteAllText(P("set/fresh.txt"), "not uploaded yet");
        _local.SetPinned("set", false);
        await _local.SettleAsync(null, _engine.GetBase, default);
        Assert.Equal("not uploaded yet", File.ReadAllText(P("set/fresh.txt")));
        Assert.Null(Info("set/fresh.txt"));
    }

    [Fact]
    public async Task Detach_leaves_an_ordinary_folder()
    {
        _remote.PutText("online.txt", "cloud only");
        _remote.PutText("local.txt", "downloaded");
        await Sync();
        Assert.Equal("downloaded", File.ReadAllText(P("local.txt")));

        _connection.Dispose();
        CloudFilesReplica.Detach(_root);
        SyncRoots.Unregister(_pairId);

        Assert.False(File.Exists(P("online.txt")));
        Assert.Equal("downloaded", File.ReadAllText(P("local.txt")));
        Assert.DoesNotContain(SyncRoots.All(), r => r.Id == SyncRoots.IdFor(_pairId));
        Assert.True(_remote.Exists("online.txt"));
    }

    [Fact]
    public void Folders_inside_another_sync_root_are_refused()
    {
        Directory.CreateDirectory(P("nested"));
        var nested = new SyncPairConfig { LocalPath = P("nested"), Mode = SyncMode.OnDemand };
        var parent = new SyncPairConfig { LocalPath = Path.GetDirectoryName(_root)!, Mode = SyncMode.FullCopy };
        var fine = new SyncPairConfig { LocalPath = Path.Combine(TestBase, "wayfarer-free-" + _pairId), Mode = SyncMode.OnDemand };

        _out.WriteLine("nested: " + FolderChecks.Check(nested));
        _out.WriteLine("parent: " + FolderChecks.Check(parent));
        _out.WriteLine("fine: " + FolderChecks.Check(fine));
        Assert.Contains("overlaps", FolderChecks.Check(nested));
        Assert.Null(FolderChecks.Check(fine));
        Assert.NotNull(FolderChecks.Check(new SyncPairConfig { LocalPath = Path.GetTempPath(), Mode = SyncMode.FullCopy }));
        Assert.NotNull(FolderChecks.Check(parent));
        Assert.NotNull(FolderChecks.Check(new SyncPairConfig { LocalPath = @"C:\", Mode = SyncMode.FullCopy }));
        Assert.NotNull(FolderChecks.Check(new SyncPairConfig { LocalPath = @"\\server\share\x", Mode = SyncMode.FullCopy }));
    }

    [Fact]
    public void Account_keys_are_encrypted_at_rest()
    {
        var protector = new DpapiProtector();
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));
        var stored = protector.Protect(secret);
        Assert.DoesNotContain(secret, stored);
        Assert.Equal(secret, protector.Unprotect(stored));
    }
}
