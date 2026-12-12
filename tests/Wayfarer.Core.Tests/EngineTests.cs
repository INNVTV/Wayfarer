using Wayfarer.Core;
using Wayfarer.Core.Local;
using Wayfarer.Core.Remote;
using Wayfarer.Core.State;
using Wayfarer.Core.Sync;

namespace Wayfarer.Core.Tests;

public sealed class Fixture : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "wayfarer-test-" + Guid.NewGuid().ToString("N"));
    public InMemoryRemoteStore Remote { get; } = new();
    public InMemoryStateStore State { get; } = new();
    public PlainLocalReplica Local { get; }
    public SyncEngine Engine { get; }
    public List<SyncActivity> Log { get; } = new();

    public Fixture(InMemoryRemoteStore? remote = null)
    {
        if (remote is not null) Remote = remote;
        Directory.CreateDirectory(Root);
        Local = new PlainLocalReplica(Root);
        Engine = new SyncEngine(Local, Remote, State, new SyncOptions { MachineName = "PC" }, a => { lock (Log) Log.Add(a); });
    }

    public string P(string rel) => Path.Combine(Root, rel.Replace('/', Path.DirectorySeparatorChar));
    public void Write(string rel, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(P(rel))!);
        File.WriteAllText(P(rel), text);
        // Two writes in the same clock tick get the same timestamp on Windows. Tests edit files faster
        // than any person or program would, so make every write visibly later than the previous one.
        var stamp = new DateTime(Math.Max(DateTime.UtcNow.Ticks, _lastWrite.Ticks + TimeSpan.TicksPerMillisecond * 10), DateTimeKind.Utc);
        _lastWrite = stamp;
        File.SetLastWriteTimeUtc(P(rel), stamp);
    }
    DateTime _lastWrite;
    public string Read(string rel) => File.ReadAllText(P(rel));
    public bool Exists(string rel) => File.Exists(P(rel)) || Directory.Exists(P(rel));

    /// <summary>Runs passes until the engine has nothing more to do.</summary>
    public async Task<SyncReport> Sync(bool allowMassDelete = false)
    {
        var report = await Engine.RunPassAsync(true, allowMassDelete, default);
        for (var i = 0; i < 4 && report.FollowUp; i++)
        {
            var next = await Engine.RunPassAsync(true, allowMassDelete, default);
            next.Uploaded += report.Uploaded; next.Downloaded += report.Downloaded; next.Conflicts += report.Conflicts;
            next.DeletedLocal += report.DeletedLocal; next.DeletedRemote += report.DeletedRemote;
            report = next;
        }
        return report;
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, true); } catch { }
    }
}

public class EngineTests
{
    [Fact]
    public async Task Uploads_new_local_files_and_folders()
    {
        using var f = new Fixture();
        f.Write("a.txt", "hello");
        f.Write("docs/sub/b.txt", "world");
        Directory.CreateDirectory(f.P("empty"));

        var r = await f.Sync();

        Assert.Equal(2, r.Uploaded);
        Assert.Equal("hello", f.Remote.ReadText("a.txt"));
        Assert.Equal("world", f.Remote.ReadText("docs/sub/b.txt"));
        Assert.True(f.Remote.Exists("empty"));
        Assert.Empty(r.Issues);
    }

    [Fact]
    public async Task Downloads_remote_files_and_keeps_their_time()
    {
        using var f = new Fixture();
        var ticks = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc).Ticks;
        f.Remote.PutText("x/y/z.txt", "remote", ticks);
        await f.Remote.CreateDirectoryAsync("hollow", default);

        var r = await f.Sync();

        Assert.Equal(1, r.Downloaded);
        Assert.Equal("remote", f.Read("x/y/z.txt"));
        Assert.Equal(ticks, File.GetLastWriteTimeUtc(f.P("x/y/z.txt")).Ticks);
        Assert.True(Directory.Exists(f.P("hollow")));
    }

    [Fact]
    public async Task Second_pass_does_nothing()
    {
        using var f = new Fixture();
        f.Write("a.txt", "1");
        f.Remote.PutText("b/c.txt", "2");
        await f.Sync();
        var uploads = f.Remote.UploadCalls;
        var downloads = f.Remote.DownloadCalls;
        var paths = f.Remote.Paths;

        var r = await f.Sync();

        Assert.False(r.AnyChange);
        Assert.Equal(uploads, f.Remote.UploadCalls);
        Assert.Equal(downloads, f.Remote.DownloadCalls);
        Assert.Equal(paths, f.Remote.Paths);
    }

    [Fact]
    public async Task Edits_travel_in_both_directions()
    {
        using var f = new Fixture();
        f.Write("a.txt", "one");
        f.Write("b.txt", "one");
        await f.Sync();

        f.Write("a.txt", "local edit");
        f.Remote.PutText("b.txt", "remote edit");
        var r = await f.Sync();

        Assert.Equal(1, r.Uploaded);
        Assert.Equal(1, r.Downloaded);
        Assert.Equal("local edit", f.Remote.ReadText("a.txt"));
        Assert.Equal("remote edit", f.Read("b.txt"));
    }

    [Fact]
    public async Task Deletes_travel_in_both_directions()
    {
        using var f = new Fixture();
        f.Write("a.txt", "one");
        f.Write("b.txt", "one");
        f.Write("keep.txt", "one");
        await f.Sync();

        File.Delete(f.P("a.txt"));
        f.Remote.Remove("b.txt");
        var r = await f.Sync();

        Assert.Equal(1, r.DeletedRemote);
        Assert.Equal(1, r.DeletedLocal);
        Assert.False(f.Remote.Exists("a.txt"));
        Assert.False(f.Exists("b.txt"));
        Assert.True(f.Exists("keep.txt"));
    }

    [Fact]
    public async Task Conflicting_edits_keep_both_versions()
    {
        using var f = new Fixture();
        f.Write("report.docx", "base");
        await f.Sync();

        f.Write("report.docx", "mine");
        f.Remote.PutText("report.docx", "theirs!");
        var r = await f.Sync();

        Assert.Equal(1, r.Conflicts);
        Assert.Equal("theirs!", f.Read("report.docx"));
        var copy = Directory.GetFiles(f.Root, "report (conflict PC *).docx").Single();
        Assert.Equal("mine", File.ReadAllText(copy));
        Assert.Equal("mine", f.Remote.ReadText(Path.GetFileName(copy)));
        Assert.Equal("theirs!", f.Remote.ReadText("report.docx"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Identical_files_on_both_sides_merge_without_transfer(bool remoteHasMd5)
    {
        using var f = new Fixture();
        f.Remote.StoreMd5 = remoteHasMd5;
        f.Write("same.txt", "identical");
        f.Remote.PutText("same.txt", "identical");

        var r = await f.Sync();

        Assert.Equal(0, r.Conflicts);
        Assert.Equal(0, r.Uploaded);
        Assert.Equal(0, r.Downloaded);
        Assert.Single(Directory.GetFiles(f.Root));
    }

    [Fact]
    public async Task First_sync_with_different_files_of_same_name_keeps_both()
    {
        using var f = new Fixture();
        f.Write("n.txt", "local version");
        f.Remote.PutText("n.txt", "remote version");

        var r = await f.Sync();

        Assert.Equal(1, r.Conflicts);
        Assert.Equal("remote version", f.Read("n.txt"));
        Assert.Equal(2, f.Remote.Paths.Count);
    }

    [Fact]
    public async Task Edit_wins_over_delete()
    {
        using var f = new Fixture();
        f.Write("a.txt", "one");
        f.Write("b.txt", "one");
        await f.Sync();

        File.Delete(f.P("a.txt"));
        f.Remote.PutText("a.txt", "remote edit");
        f.Write("b.txt", "local edit");
        f.Remote.Remove("b.txt");
        await f.Sync();

        Assert.Equal("remote edit", f.Read("a.txt"));
        Assert.Equal("local edit", f.Remote.ReadText("b.txt"));
    }

    [Fact]
    public async Task Folder_deletes_travel_in_both_directions()
    {
        using var f = new Fixture();
        f.Write("one/a.txt", "1");
        f.Write("two/deep/b.txt", "2");
        await f.Sync();
        Assert.False(f.Remote.Exists("one")); // a folder with content needs no marker

        Directory.Delete(f.P("one"), true);
        foreach (var p in f.Remote.Paths.Where(p => p.StartsWith("two"))) f.Remote.Remove(p);
        await f.Sync();

        Assert.DoesNotContain(f.Remote.Paths, p => p.StartsWith("one"));
        Assert.False(f.Exists("two"));
        Assert.Empty(f.State.LoadAll());
    }

    [Fact]
    public async Task Deleting_the_last_file_keeps_its_folder()
    {
        using var f = new Fixture();
        f.Remote.PutText("photos/a.jpg", "img"); // folder exists only as a prefix
        await f.Sync();

        File.Delete(f.P("photos/a.jpg"));
        await f.Sync();
        await f.Sync();

        Assert.True(Directory.Exists(f.P("photos")));
        Assert.False(f.Remote.Exists("photos/a.jpg"));
        Assert.True(f.Remote.Exists("photos")); // kept as a folder marker
    }

    [Fact]
    public async Task Folders_with_content_get_no_marker()
    {
        using var f = new Fixture();
        f.Write("docs/sub/b.txt", "world");
        Directory.CreateDirectory(f.P("outer/inner")); // only the empty leaf needs a marker

        await f.Sync();
        await f.Sync();

        Assert.Equal(new[] { "docs/sub/b.txt", "outer/inner" }, f.Remote.Paths);
    }

    [Fact]
    public async Task Marker_is_removed_once_the_folder_has_a_file_and_returns_when_it_is_empty_again()
    {
        using var f = new Fixture();
        Directory.CreateDirectory(f.P("box"));
        await f.Sync();
        Assert.True(f.Remote.Exists("box"));

        f.Write("box/a.txt", "1");
        await f.Sync();
        Assert.Equal(new[] { "box/a.txt" }, f.Remote.Paths);

        File.Delete(f.P("box/a.txt"));
        await f.Sync();
        await f.Sync();
        Assert.Equal(new[] { "box" }, f.Remote.Paths);
        Assert.True(Directory.Exists(f.P("box")));
    }

    [Fact]
    public async Task Markers_from_other_tools_are_left_alone()
    {
        using var f = new Fixture();
        f.Remote.PutForeignMarker("archive");
        f.Remote.PutText("archive/a.txt", "1");

        await f.Sync();
        f.Write("archive/b.txt", "2");
        await f.Sync();
        await f.Sync();

        Assert.True(f.Remote.Exists("archive"));
        Assert.True(Directory.Exists(f.P("archive")));
    }

    [Fact]
    public async Task Folder_changes_reach_a_second_pc()
    {
        using var a = new Fixture();
        using var b = new Fixture(a.Remote);
        a.Write("plans/keel.txt", "1");
        a.Write("plans/old/ribs.txt", "2");
        Directory.CreateDirectory(a.P("empty"));
        await a.Sync();
        await b.Sync();
        Assert.Equal("2", b.Read("plans/old/ribs.txt"));
        Assert.True(Directory.Exists(b.P("empty")));

        // Emptying a folder on one PC keeps it, empty, on both.
        File.Delete(a.P("plans/old/ribs.txt"));
        await a.Sync();
        await b.Sync();
        await b.Sync();
        Assert.True(Directory.Exists(a.P("plans/old")));
        Assert.True(Directory.Exists(b.P("plans/old")));
        Assert.False(b.Exists("plans/old/ribs.txt"));

        // Putting a file into the other PC's empty folder works and drops the marker.
        b.Write("empty/note.txt", "3");
        await b.Sync();
        await a.Sync();
        Assert.Equal("3", a.Read("empty/note.txt"));
        Assert.False(a.Remote.Exists("empty"));

        // Deleting a folder that has files removes it on both.
        Directory.Delete(a.P("plans"), true);
        await a.Sync();
        await b.Sync();
        await b.Sync();
        Assert.False(b.Exists("plans"));
        Assert.DoesNotContain(a.Remote.Paths, p => p.StartsWith("plans"));
        await a.Sync();
        Assert.False(a.Exists("plans"));

        // Deleting an empty subfolder leaves its parent in place on both.
        Directory.CreateDirectory(a.P("outer/inner"));
        await a.Sync();
        await b.Sync();
        Directory.Delete(a.P("outer/inner"));
        await a.Sync();
        await a.Sync();
        await b.Sync();
        await b.Sync();
        Assert.True(Directory.Exists(a.P("outer")));
        Assert.True(Directory.Exists(b.P("outer")));
        Assert.False(b.Exists("outer/inner"));
    }

    [Fact]
    public async Task Refuses_to_wipe_a_side_without_confirmation()
    {
        using var f = new Fixture();
        for (var i = 0; i < 6; i++) f.Write($"f{i}.txt", "x");
        await f.Sync();

        foreach (var file in Directory.GetFiles(f.Root)) File.Delete(file);
        await Assert.ThrowsAsync<SyncSafetyException>(() => f.Sync());
        Assert.Equal(6, f.Remote.Paths.Count);

        // Restore: forget history and merge.
        f.Engine.ResetState();
        await f.Sync();
        Assert.Equal(6, Directory.GetFiles(f.Root).Length);

        // Now really delete, with confirmation.
        foreach (var file in Directory.GetFiles(f.Root)) File.Delete(file);
        await f.Sync(allowMassDelete: true);
        Assert.Empty(f.Remote.Paths);
    }

    [Fact]
    public async Task Refuses_when_container_is_suddenly_empty()
    {
        using var f = new Fixture();
        for (var i = 0; i < 6; i++) f.Write($"f{i}.txt", "x");
        await f.Sync();
        foreach (var p in f.Remote.Paths) f.Remote.Remove(p);

        await Assert.ThrowsAsync<SyncSafetyException>(() => f.Sync());
        Assert.Equal(6, Directory.GetFiles(f.Root).Length);
    }

    [Fact]
    public async Task Skips_names_windows_cannot_store_and_temp_files()
    {
        using var f = new Fixture();
        f.Remote.PutText("bad:name.txt", "x");
        f.Remote.PutText("dir/CON.txt", "x");
        f.Remote.PutText("good.txt", "x");
        f.Write("~$draft.docx", "lock");
        f.Write("work.tmp", "tmp");

        var r = await f.Sync();

        Assert.Equal(2, r.Issues.Count);
        Assert.True(f.Exists("good.txt"));
        Assert.Equal(3, f.Remote.Paths.Count); // nothing uploaded, nothing deleted
        Assert.False(f.Exists("dir"));
    }

    [Fact]
    public async Task Stale_listing_never_overwrites_a_newer_blob()
    {
        using var f = new Fixture();
        f.Write("a.txt", "base");
        await f.Engine.RunPassAsync(true, false, default);

        f.Remote.PutText("a.txt", "theirs"); // changed after our last listing
        f.Write("a.txt", "mine!");
        var r = await f.Engine.RunPassAsync(false, false, default); // uses the cached listing

        Assert.Equal("theirs", f.Remote.ReadText("a.txt"));
        Assert.True(r.FollowUp);
        await f.Sync();
        Assert.Equal("theirs", f.Read("a.txt"));
        Assert.Contains(f.Remote.Paths, p => p.Contains("conflict"));
    }

    [Fact]
    public async Task File_and_folder_with_same_name_is_reported_not_destroyed()
    {
        using var f = new Fixture();
        f.Remote.PutText("thing", "a file");
        f.Remote.PutText("thing/inner.txt", "inside");

        var r = await f.Sync();

        Assert.NotEmpty(r.Issues);
        Assert.Equal("inside", f.Read("thing/inner.txt"));
        Assert.Equal("a file", f.Remote.ReadText("thing"));
    }

    [Fact]
    public async Task State_survives_restart()
    {
        using var f = new Fixture();
        var db = Path.Combine(Path.GetTempPath(), "wayfarer-state-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            f.Write("a.txt", "1");
            using (var state = new SqliteStateStore(db))
                await new SyncEngine(f.Local, f.Remote, state).RunPassAsync(true, false, default);

            File.Delete(f.P("a.txt"));
            using (var state = new SqliteStateStore(db))
            {
                var r = await new SyncEngine(f.Local, f.Remote, state).RunPassAsync(true, false, default);
                Assert.Equal(1, r.DeletedRemote);
            }
            Assert.False(f.Remote.Exists("a.txt"));
        }
        finally
        {
            foreach (var file in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(db) + "*")) File.Delete(file);
        }
    }

    [Fact]
    public async Task Runner_syncs_local_changes_as_they_happen()
    {
        using var f = new Fixture();
        await using var runner = new SyncPairRunner(f.Local, f.Engine, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(200));
        runner.Start();
        await WaitFor(() => runner.Status.State == PairState.UpToDate);

        f.Write("live/new.txt", "typed just now");
        await WaitFor(() => f.Remote.ReadText("live/new.txt") == "typed just now");

        f.Remote.PutText("from-cloud.txt", "hi");
        await WaitFor(() => f.Exists("from-cloud.txt"));

        File.Delete(f.P("live/new.txt"));
        await WaitFor(() => !f.Remote.Exists("live/new.txt"));
    }

    [Fact]
    public async Task Runner_reports_offline_and_recovers()
    {
        using var f = new Fixture();
        f.Remote.Offline = true;
        await using var runner = new SyncPairRunner(f.Local, f.Engine, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(100));
        runner.Start();
        await WaitFor(() => runner.Status.State is PairState.Error or PairState.Offline);

        f.Remote.Offline = false;
        f.Write("a.txt", "x");
        runner.SyncNow();
        await WaitFor(() => f.Remote.Exists("a.txt"));
    }

    static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 200; i++)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail("Timed out waiting for sync");
    }
}
