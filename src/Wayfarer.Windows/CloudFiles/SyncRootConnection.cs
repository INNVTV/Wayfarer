using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.CloudFilters;
using Wayfarer.Core;
using Wayfarer.Core.Remote;

namespace Wayfarer.Windows.CloudFiles;

/// <summary>
/// Connects this process to a registered sync root and answers Windows' requests for file data
/// (opening an online-only file) by streaming the blob into the placeholder.
/// </summary>
public sealed class SyncRootConnection : IDisposable
{
    const int StatusCloudFileUnsuccessful = unchecked((int)0xC000CF12);
    const int StatusCloudFileNetworkUnavailable = unchecked((int)0xC000CF11);
    const int StatusCloudFileNotInSync = unchecked((int)0xC000CF08);
    const int ChunkSize = 1 << 20;

    readonly IRemoteStore _remote;
    readonly Action<string>? _onStale;
    readonly Action<SyncActivity>? _activity;
    readonly ConcurrentDictionary<long, CancellationTokenSource> _fetches = new();
    readonly CancellationTokenSource _closing = new();
    GCHandle _self;
    CF_CONNECTION_KEY _key;
    bool _connected;

    /// <param name="onStale">Called with a file path when its placeholder no longer matches the container.</param>
    public unsafe SyncRootConnection(string rootPath, IRemoteStore remote, Action<string>? onStale = null, Action<SyncActivity>? activity = null)
    {
        _remote = remote;
        _onStale = onStale;
        _activity = activity;
        _self = GCHandle.Alloc(this);
        var table = stackalloc CF_CALLBACK_REGISTRATION[3];
        table[0] = new CF_CALLBACK_REGISTRATION { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_DATA, Callback = &OnFetchData };
        table[1] = new CF_CALLBACK_REGISTRATION { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_CANCEL_FETCH_DATA, Callback = &OnCancelFetchData };
        table[2] = new CF_CALLBACK_REGISTRATION { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NONE, Callback = null };
        CF_CONNECTION_KEY key;
        fixed (char* pRoot = rootPath)
        {
            var hr = PInvoke.CfConnectSyncRoot(pRoot, table, (void*)GCHandle.ToIntPtr(_self),
                CF_CONNECT_FLAGS.CF_CONNECT_FLAG_REQUIRE_FULL_FILE_PATH, &key);
            if (hr.Value < 0)
            {
                _self.Free();
                Cf.Check(hr, "Connecting the sync folder");
            }
        }
        _key = key;
        _connected = true;
    }

    public int FetchCount;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static unsafe void OnFetchData(CF_CALLBACK_INFO* info, CF_CALLBACK_PARAMETERS* parameters)
    {
        try
        {
            if (GCHandle.FromIntPtr((nint)info->CallbackContext).Target is not SyncRootConnection self) return;
            var request = new FetchRequest(
                info->ConnectionKey, info->TransferKey, info->RequestKey, info->FileSize,
                new ReadOnlySpan<byte>(info->FileIdentity, (int)info->FileIdentityLength).ToArray(),
                parameters->FetchData.RequiredFileOffset, parameters->FetchData.RequiredLength,
                info->NormalizedPath.ToString());
            var cts = CancellationTokenSource.CreateLinkedTokenSource(self._closing.Token);
            self._fetches[request.TransferKey] = cts;
            _ = Task.Run(() => self.FetchAsync(request, cts));
        }
        catch
        {
            // Never let an exception cross into Windows. The request times out on its own.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static unsafe void OnCancelFetchData(CF_CALLBACK_INFO* info, CF_CALLBACK_PARAMETERS* parameters)
    {
        try
        {
            if (GCHandle.FromIntPtr((nint)info->CallbackContext).Target is SyncRootConnection self &&
                self._fetches.TryRemove(info->TransferKey, out var cts))
                cts.Cancel();
        }
        catch { }
    }

    sealed record FetchRequest(CF_CONNECTION_KEY ConnectionKey, long TransferKey, long RequestKey, long FileSize,
        byte[] Identity, long Offset, long Length, string Path);

    async Task FetchAsync(FetchRequest request, CancellationTokenSource cts)
    {
        Interlocked.Increment(ref FetchCount);
        var status = StatusCloudFileUnsuccessful;
        try
        {
            var source = Cf.ParseIdentity(request.Identity) ?? throw new IOException("The placeholder has no cloud identity.");
            // Ranges handed to Windows must start and end on 4 KB boundaries (or at the end of the file).
            var start = request.Offset & ~4095L;
            var end = Math.Min(request.FileSize, (request.Offset + request.Length + 4095) & ~4095L);
            var sink = new TransferSink(request, start);
            await _remote.DownloadAsync(source.Path, source.ETag, start, end - start, sink, cts.Token);
            sink.Complete();
            if (sink.Position != end) throw new IOException($"The container returned {sink.Position - start} bytes, expected {end - start}.");
            _activity?.Invoke(new SyncActivity(DateTimeOffset.Now, ActivityKind.Downloaded, source.Path, "Opened on demand"));
            return;
        }
        catch (OperationCanceledException) { return; }
        catch (Exception e)
        {
            if (e is RemotePreconditionFailedException or RemoteNotFoundException)
            {
                status = StatusCloudFileNotInSync;
                try { _onStale?.Invoke(request.Path); } catch { }
            }
            else if (e is RemoteUnavailableException) status = StatusCloudFileNetworkUnavailable;
            _activity?.Invoke(new SyncActivity(DateTimeOffset.Now, ActivityKind.Error, request.Path, "Could not download: " + e.Message));
        }
        finally
        {
            _fetches.TryRemove(new KeyValuePair<long, CancellationTokenSource>(request.TransferKey, cts));
            cts.Dispose();
        }
        try { Fail(request, status); } catch { }
    }

    static unsafe void Fail(FetchRequest request, int status) => Transfer(request, null, request.Offset, request.Length, status);

    static unsafe void Transfer(FetchRequest request, byte* buffer, long offset, long length, int status)
    {
        var info = new CF_OPERATION_INFO
        {
            StructSize = (uint)sizeof(CF_OPERATION_INFO),
            Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA,
            ConnectionKey = request.ConnectionKey,
            TransferKey = request.TransferKey,
            RequestKey = request.RequestKey,
        };
        var parameters = new CF_OPERATION_PARAMETERS();
        parameters.ParamSize = (uint)(sizeof(CF_OPERATION_PARAMETERS) - sizeof(CF_OPERATION_PARAMETERS._Anonymous_e__Union) +
                                      sizeof(CF_OPERATION_PARAMETERS._Anonymous_e__Union._TransferData_e__Struct));
        parameters.TransferData.CompletionStatus = new NTSTATUS(status);
        parameters.TransferData.Buffer = buffer;
        parameters.TransferData.Offset = offset;
        parameters.TransferData.Length = length;
        Cf.Check(PInvoke.CfExecute(&info, &parameters), "Transferring file data");
    }

    /// <summary>Receives downloaded bytes and hands them to Windows in aligned chunks.</summary>
    sealed class TransferSink(FetchRequest request, long start) : Stream
    {
        readonly byte[] _buffer = new byte[ChunkSize];
        int _fill;
        long _position = start;

        public override void Write(ReadOnlySpan<byte> data)
        {
            while (data.Length > 0)
            {
                var n = Math.Min(data.Length, _buffer.Length - _fill);
                data[..n].CopyTo(_buffer.AsSpan(_fill));
                _fill += n;
                data = data[n..];
                if (_fill == _buffer.Length) Send();
            }
        }

        public void Complete() { if (_fill > 0) Send(); }

        unsafe void Send()
        {
            fixed (byte* p = _buffer) Transfer(request, p, _position, _fill, 0);
            _position += _fill;
            _fill = 0;
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.AsSpan(offset, count));
            return Task.CompletedTask;
        }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position + _fill; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    public void Dispose()
    {
        if (!_connected) return;
        _connected = false;
        _closing.Cancel();
        PInvoke.CfDisconnectSyncRoot(_key);
        _self.Free();
    }
}
