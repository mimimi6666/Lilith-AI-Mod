#nullable enable
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using static LilithMono.Pipes.LocalPipeWindows;

namespace LilithMono.Pipes;

// The Unity player does not ship System.IO.Pipes. This adapter implements
// only the local, asynchronous duplex byte streams used by the game bridge.
// Framing, PID admission, deadlines, tokens and generation checks stay in
// the existing callers and the unmodified .NET Runtime server.
[Flags]
public enum PipeOptions { Asynchronous = 0x40000000, CurrentUserOnly = 0x20000000 }
public enum PipeDirection { InOut = 3 }
public enum PipeTransmissionMode { Byte = 0 }

public sealed class NamedPipeServerStream : PipeStream
{
    public const int MaxAllowedServerInstances = -1;

    public NamedPipeServerStream(string pipeName, PipeDirection direction, int maxNumberOfServerInstances,
        PipeTransmissionMode transmissionMode, PipeOptions options, int inBufferSize = 0, int outBufferSize = 0)
    {
        if (direction != PipeDirection.InOut || transmissionMode != PipeTransmissionMode.Byte ||
            options != (PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            throw new NotSupportedException("A current-user asynchronous duplex byte pipe is required.");
        if (maxNumberOfServerInstances != -1 && (maxNumberOfServerInstances < 1 || maxNumberOfServerInstances > 254))
            throw new ArgumentOutOfRangeException(nameof(maxNumberOfServerInstances));
        if (inBufferSize < 0 || outBufferSize < 0) throw new ArgumentOutOfRangeException();
        Attach(CreateServer(PathFor(pipeName), maxNumberOfServerInstances, inBufferSize, outBufferSize));
    }

    public async Task WaitForConnectionAsync(CancellationToken cancellationToken)
    {
        if (IsConnected) throw new InvalidOperationException("Pipe already connected.");
        await TransferAsync(Operation.Accept, null, 0, 0, cancellationToken).ConfigureAwait(false);
        Connected = true;
    }
}

public sealed class NamedPipeClientStream : PipeStream
{
    private readonly string _path;
    private readonly bool _currentUserOnly;

    public NamedPipeClientStream(string serverName, string pipeName, PipeDirection direction, PipeOptions options)
    {
        if (serverName != "." || direction != PipeDirection.InOut ||
            (options & ~PipeOptions.CurrentUserOnly) != PipeOptions.Asynchronous)
            throw new NotSupportedException("Only local asynchronous duplex pipes are supported.");
        _path = PathFor(pipeName);
        _currentUserOnly = (options & PipeOptions.CurrentUserOnly) != 0;
    }

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        using var request = LinkLifetime(cancellationToken);
        // Never block the Unity thread waiting for the Runtime to start.
        for (int delay = 5; ; delay = Math.Min(delay * 2, 50))
        {
            request.Token.ThrowIfCancellationRequested();
            var candidate = TryConnect(_path, _currentUserOnly);
            if (candidate != null)
            {
                Attach(candidate);
                Connected = true;
                return;
            }
            await Task.Delay(delay, request.Token).ConfigureAwait(false);
        }
    }
}

public abstract class PipeStream : Stream
{
    // Unity unloads Mono while our worker threads may still be waiting for a
    // native accept/read. Signal their existing CancelIoEx registrations first.
    private static readonly CancellationTokenSource ProcessShutdown = new();
    internal static void StopForProcessExit() => ProcessShutdown.Cancel();
    protected PipeStream() => ProcessShutdown.Token.ThrowIfCancellationRequested();

    private readonly object _sync = new object();
    private readonly CancellationTokenSource _shutdown = new CancellationTokenSource();
    private SafePipeHandle? _handle;
    private volatile bool _disposed;
    protected volatile bool Connected;
    public bool IsConnected => Connected && !_disposed;
    public SafePipeHandle SafePipeHandle => _handle ?? throw new InvalidOperationException("No open pipe.");
    public override bool CanRead => !_disposed;
    public override bool CanWrite => !_disposed;
    public override bool CanSeek => false;
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Length => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected void Attach(SafePipeHandle handle)
    {
        lock (_sync)
        {
            if (_disposed || _handle != null)
            {
                handle.Dispose();
                if (_disposed) throw new ObjectDisposedException(nameof(PipeStream));
                throw new InvalidOperationException("Pipe already opened.");
            }
            _handle = handle;
        }
    }

    protected CancellationTokenSource LinkLifetime(CancellationToken token)
    {
        lock (_sync)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(PipeStream));
            return CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token, ProcessShutdown.Token);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
            }
            _shutdown.Cancel();
            _handle?.Dispose();
            _shutdown.Dispose();
        }
        base.Dispose(disposing);
    }

    // Writes are unbuffered. FlushFileBuffers on a pipe would wait for a peer
    // to read the full frame and would not respect the exchange deadline.
    public override void Flush() { if (!IsConnected) throw new IOException("Pipe disconnected."); }
    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Flush();
        return Task.CompletedTask;
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        TransferAsync(Operation.Read, buffer, offset, count, cancellationToken);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        TransferAsync(Operation.Write, buffer, offset, count, cancellationToken);

    protected enum Operation { Accept, Read, Write }

    protected async Task<int> TransferAsync(Operation operation, byte[]? buffer, int offset, int count, CancellationToken token)
    {
        using var request = LinkLifetime(token);
        request.Token.ThrowIfCancellationRequested();
        if (operation != Operation.Accept)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (offset < 0 || count < 0 || offset > buffer.Length - count) throw new ArgumentOutOfRangeException();
            if (!IsConnected) throw new IOException("Pipe disconnected.");
            if (count == 0) return 0;
        }
        var handle = SafePipeHandle;
        bool acquired = false;
        try
        {
            handle.DangerousAddRef(ref acquired);
            var raw = handle.DangerousGetHandle();
            return await Task.Run(() => Transfer(raw, operation, buffer, offset, count, request.Token),
                request.Token).ConfigureAwait(false);
        }
        finally { if (acquired) handle.DangerousRelease(); }
    }

    private int Transfer(IntPtr pipe, Operation operation, byte[]? buffer, int offset, int count, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        IntPtr signal = CreateEventW(IntPtr.Zero, true, false, IntPtr.Zero);
        if (signal == IntPtr.Zero) throw Failure(Marshal.GetLastWin32Error());
        IntPtr overlapped = IntPtr.Zero;
        GCHandle pinned = default;
        try
        {
            overlapped = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(OverlappedBlock)));
            Marshal.StructureToPtr(new OverlappedBlock { Event = signal }, overlapped, false);
            int bytes = 0;
            bool done;
            if (operation == Operation.Accept)
                done = ConnectNamedPipe(pipe, overlapped);
            else
            {
                pinned = GCHandle.Alloc(buffer!, GCHandleType.Pinned);
                var data = IntPtr.Add(pinned.AddrOfPinnedObject(), offset);
                done = operation == Operation.Read
                    ? ReadFile(pipe, data, count, out bytes, overlapped)
                    : WriteFile(pipe, data, count, out bytes, overlapped);
            }
            int error = done ? 0 : Marshal.GetLastWin32Error();
            if (error == IoPending)
            {
                // Register after issuing I/O, so pre-cancelled tokens also
                // cancel an actual outstanding operation. Drain before unpinning.
                try
                {
                    using var cancel = token.Register(() => CancelIoEx(pipe, overlapped));
                    error = GetOverlappedResult(pipe, overlapped, out bytes, true)
                        ? 0 : Marshal.GetLastWin32Error();
                }
                catch
                {
                    CancelIoEx(pipe, overlapped);
                    GetOverlappedResult(pipe, overlapped, out _, true);
                    throw;
                }
            }
            if (operation == Operation.Accept && error == PipeConnected) return 0;
            if (error != 0)
            {
                token.ThrowIfCancellationRequested();
                if (error == BrokenPipe || error == NoData || error == PipeNotConnected)
                {
                    Connected = false;
                    if (operation == Operation.Read) return 0;
                }
                throw Failure(error);
            }
            if (operation == Operation.Write && bytes != count)
                throw new IOException("Incomplete local pipe write.");
            return bytes;
        }
        finally
        {
            if (pinned.IsAllocated) pinned.Free();
            if (overlapped != IntPtr.Zero) Marshal.FreeHGlobal(overlapped);
            CloseHandle(signal);
        }
    }
}
