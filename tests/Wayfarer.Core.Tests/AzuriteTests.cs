using System.Text;
using Azure.Storage;
using Azure.Storage.Blobs;
using Wayfarer.Core.Local;
using Wayfarer.Core.Remote;
using Wayfarer.Core.State;
using Wayfarer.Core.Sync;

namespace Wayfarer.Core.Tests;

/// <summary>
/// Runs the real Azure client against the Azurite emulator. Enabled when WAYFARER_AZURITE=1
/// (start it with: npx azurite-blob --inMemoryPersistence --skipApiVersionCheck).
/// </summary>
public class AzuriteTests
{
    const string Account = "devstoreaccount1";
    const string Key = "Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==";
    static readonly Uri Service = new("http://127.0.0.1:10000/" + Account);

    static bool Enabled => Environment.GetEnvironmentVariable("WAYFARER_AZURITE") == "1";

    static async Task<AzureBlobRemoteStore> NewStore(string? prefix = null)
    {
        var name = "t" + Guid.NewGuid().ToString("N");
        var container = new BlobContainerClient(new Uri(Service + "/" + name), new StorageSharedKeyCredential(Account, Key));
        await container.CreateAsync();
        return new AzureBlobRemoteStore(Account, Key, name, prefix, serviceUri: Service);
    }

    static MemoryStream Bytes(string s) => new(Encoding.UTF8.GetBytes(s));

    static async Task<string> Text(IRemoteStore store, string path, string? etag = null, long offset = 0, long? length = null)
    {
        var ms = new MemoryStream();
        await store.DownloadAsync(path, etag, offset, length, ms, default);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    [Fact]
    public async Task Store_operations_round_trip()
    {
        if (!Enabled) return;
        var store = await NewStore("sub/folder");
        await store.TestAsync(default);

        var a = await store.UploadAsync("dir/a.txt", Bytes("hello world"), 123456789, null, UploadCondition.IfNotExists, null, default);
        await Assert.ThrowsAsync<RemotePreconditionFailedException>(() =>
            store.UploadAsync("dir/a.txt", Bytes("x"), 1, null, UploadCondition.IfNotExists, null, default));
        await Assert.ThrowsAsync<RemotePreconditionFailedException>(() =>
            store.UploadAsync("dir/a.txt", Bytes("x"), 1, null, UploadCondition.IfMatch, "0x1234", default));
        var a2 = await store.UploadAsync("dir/a.txt", Bytes("hello again"), 5, null, UploadCondition.IfMatch, a.ETag, default);
        Assert.NotEqual(a.ETag, a2.ETag);

        await store.CreateDirectoryAsync("empty", default);
        await store.CreateDirectoryAsync("empty", default); // idempotent
        await store.UploadAsync("zero.bin", new MemoryStream(), 7, null, UploadCondition.None, null, default);

        var items = new List<RemoteItem>();
        await foreach (var i in store.ListAsync(default)) items.Add(i);
        Assert.Equal(new[] { "dir/a.txt", "empty", "zero.bin" }, items.Select(i => i.Path).OrderBy(p => p, StringComparer.Ordinal));
        var listed = items.Single(i => i.Path == "dir/a.txt");
        Assert.Equal(a2.ETag, listed.ETag);
        Assert.Equal(11, listed.Size);
        Assert.Equal(5, listed.SourceMtimeTicks);
        Assert.True(items.Single(i => i.Path == "empty").IsDirectory);
        Assert.Equal(listed.ETag, (await store.GetAsync("dir/a.txt", default))!.ETag);
        Assert.Null(await store.GetAsync("missing", default));

        Assert.Equal("hello again", await Text(store, "dir/a.txt", a2.ETag));
        Assert.Equal("again", await Text(store, "dir/a.txt", a2.ETag, 6, 5));
        Assert.Equal("", await Text(store, "zero.bin"));
        await Assert.ThrowsAsync<RemotePreconditionFailedException>(() => Text(store, "dir/a.txt", a.ETag));
        await Assert.ThrowsAsync<RemoteNotFoundException>(() => Text(store, "missing"));

        var copy = await store.CopyAsync("dir/a.txt", a2.ETag, "dir/copy of a.txt", default);
        Assert.Equal("hello again", await Text(store, copy.Path));
        Assert.Equal(5, copy.SourceMtimeTicks);

        await Assert.ThrowsAsync<RemotePreconditionFailedException>(() => store.DeleteAsync("dir/a.txt", a.ETag, default));
        await store.DeleteAsync("dir/a.txt", a2.ETag, default);
        await store.DeleteAsync("dir/a.txt", null, default); // already gone is fine
        Assert.Null(await store.GetAsync("dir/a.txt", default));
    }

    [Fact]
    public async Task Bad_key_and_missing_container_are_explained()
    {
        if (!Enabled) return;
        var wrongKey = new AzureBlobRemoteStore(Account, Convert.ToBase64String(new byte[64]), "whatever", serviceUri: Service);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => wrongKey.TestAsync(default));
        var missing = new AzureBlobRemoteStore(Account, Key, "does-not-exist", serviceUri: Service);
        var e = await Assert.ThrowsAsync<RemoteContainerMissingException>(() => missing.TestAsync(default));
        Assert.Contains("container does not exist", e.Message);
    }

    [Fact]
    public async Task Two_computers_stay_in_sync_through_one_container()
    {
        if (!Enabled) return;
        var store = await NewStore();
        using var pc1 = new Fixture();
        using var pc2 = new Fixture();
        var e1 = new SyncEngine(pc1.Local, store, new InMemoryStateStore(), new SyncOptions { MachineName = "PC1" });
        var e2 = new SyncEngine(pc2.Local, store, new InMemoryStateStore(), new SyncOptions { MachineName = "PC2" });
        async Task Both()
        {
            for (var i = 0; i < 3; i++)
            {
                await e1.RunPassAsync(true, false, default);
                await e2.RunPassAsync(true, false, default);
            }
        }

        pc1.Write("notes/todo.txt", "buy axe");
        pc1.Write("big.bin", new string('x', 300_000));
        Directory.CreateDirectory(pc1.P("empty folder"));
        await Both();
        Assert.Equal("buy axe", pc2.Read("notes/todo.txt"));
        Assert.Equal(300_000, new FileInfo(pc2.P("big.bin")).Length);
        Assert.True(Directory.Exists(pc2.P("empty folder")));
        Assert.Equal(File.GetLastWriteTimeUtc(pc1.P("notes/todo.txt")), File.GetLastWriteTimeUtc(pc2.P("notes/todo.txt")));

        pc2.Write("notes/todo.txt", "buy axe and shield");
        await Both();
        Assert.Equal("buy axe and shield", pc1.Read("notes/todo.txt"));

        pc1.Write("notes/todo.txt", "pc1 says");
        pc2.Write("notes/todo.txt", "pc2 says!");
        await Both();
        Assert.Equal(pc1.Read("notes/todo.txt"), pc2.Read("notes/todo.txt"));
        Assert.Equal(2, Directory.GetFiles(pc1.P("notes")).Length);
        Assert.Equal(2, Directory.GetFiles(pc2.P("notes")).Length);

        Directory.Delete(pc2.P("notes"), true);
        File.Delete(pc2.P("big.bin"));
        Directory.Delete(pc2.P("empty folder"));
        await Both();
        Assert.Empty(Directory.GetFileSystemEntries(pc1.Root));
        var left = new List<RemoteItem>();
        await foreach (var i in store.ListAsync(default)) left.Add(i);
        Assert.Empty(left);
    }
}

public class AzureErrorTests
{
    [Fact]
    public async Task Unreachable_account_gives_a_short_reason()
    {
        var store = new AzureBlobRemoteStore("nosuchaccount", Convert.ToBase64String(new byte[64]), "c",
            serviceUri: new Uri("http://127.0.0.1:9"), maxRetries: 1);
        var e = await Assert.ThrowsAsync<RemoteUnavailableException>(() => store.TestAsync(default));
        Assert.StartsWith("Cannot reach the storage account: ", e.Message);
        Assert.DoesNotContain("Retry failed", e.Message);
        Assert.True(e.Message.Length < 160, e.Message);
    }
}
