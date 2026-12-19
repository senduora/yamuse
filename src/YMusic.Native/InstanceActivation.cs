using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;

namespace YMusic.Native;

// The mutex still owns admission to the profile. This endpoint has one command
// and never forwards startup arguments, paths, credentials or window handles.
internal sealed class InstanceActivation : IDisposable
{
    private const byte Show = 1;
    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource<MainWindow> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _server;
    private int _pending, _disposed;

    private static string PipeName()
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        return $"YMusic.Native.Show.{process.SessionId}.{identity.User!.Value}";
    }

    internal static InstanceActivation? TryListen(string? name = null)
    {
        try { return new(name ?? PipeName()); }
        catch (Exception error) when (Unavailable(error))
        {
            Trace.TraceWarning("Yamuse activation: {0}", error.GetType().Name);
            return null;
        }
    }

    private InstanceActivation(string name)
        => _server = ServeAsync(CreatePipe(name), name, _lifetime.Token);

    internal void Attach(MainWindow window) => _ready.SetResult(window);

    // Runs only in the short-lived launcher, before any WPF dispatcher is started.
    internal static bool Request(string? name = null, int timeoutMs = 2000)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", name ?? PipeName(), PipeDirection.InOut,
                Options, TokenImpersonationLevel.Anonymous);
            using var deadline = new CancellationTokenSource(timeoutMs);
            pipe.Connect(timeoutMs);
            if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid) && pid is > 0 and < uint.MaxValue)
                _ = AllowSetForegroundWindow(pid);
            var data = new byte[] { Show };
            pipe.WriteAsync(data.AsMemory(), deadline.Token).AsTask().GetAwaiter().GetResult();
            return pipe.ReadAsync(data.AsMemory(), deadline.Token).AsTask().GetAwaiter().GetResult() == 1 && data[0] == Show;
        }
        catch (Exception error) when (Unavailable(error) || error is TimeoutException or OperationCanceledException) { return false; }
    }

    private static NamedPipeServerStream CreatePipe(string name)
        => new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, Options);

    private async Task ServeAsync(NamedPipeServerStream pipe, string name, CancellationToken lifetime)
    {
        var data = new byte[1];
        try
        {
            using var process = Process.GetCurrentProcess();
            var session = (uint)process.SessionId;
            while (!lifetime.IsCancellationRequested)
            {
                try { await pipe.WaitForConnectionAsync(lifetime).ConfigureAwait(false); }
                catch (IOException ex) when (ex.HResult == unchecked((int)0x800700E8)) // ERROR_NO_DATA
                {
                    // The client closed before ConnectNamedPipe finished.
                    pipe.Dispose();
                    if (lifetime.IsCancellationRequested) return;
                    pipe = CreatePipe(name);
                    continue;
                }
                try
                {
                    using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                    request.CancelAfter(TimeSpan.FromSeconds(1));
                    if (!GetNamedPipeClientSessionId(pipe.SafePipeHandle, out var client) || client != session
                        || await pipe.ReadAsync(data.AsMemory(), request.Token).ConfigureAwait(false) != 1 || data[0] != Show) continue;
                    // Acknowledge queuing independently of WPF layout or startup.
                    if (Interlocked.Exchange(ref _pending, 1) == 0) _ = ShowAsync(lifetime);
                    await pipe.WriteAsync(data.AsMemory(), request.Token).ConfigureAwait(false);
                    // Disconnect discards unread replies. Wait for the client to close.
                    await pipe.ReadAsync(data.AsMemory(), request.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or OperationCanceledException) { }
                finally
                {
                    try { pipe.Disconnect(); }
                    catch (IOException) { }
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (Unavailable(error)) { Trace.TraceWarning("Yamuse activation: {0}", error.GetType().Name); }
        finally { pipe.Dispose(); }
    }

    private async Task ShowAsync(CancellationToken lifetime)
    {
        try
        {
            var window = await _ready.Task.WaitAsync(lifetime).ConfigureAwait(false);
            await window.Dispatcher.InvokeAsync(() =>
            {
                Interlocked.Exchange(ref _pending, 0);
                if (!lifetime.IsCancellationRequested) window.ShowExistingWindow();
            }, DispatcherPriority.Normal, lifetime).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (Unavailable(error)) { Trace.TraceWarning("Yamuse window: {0}", error.GetType().Name); }
    }

    private static bool Unavailable(Exception error)
        => error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _lifetime.Cancel();
        // Program releases the instance mutex immediately after this returns.
        // Finish closing the pipe first, or a fast restart can lose its listener.
        // All server waits are cancellable and independent of the dispatcher.
        try { _server.GetAwaiter().GetResult(); }
        finally { _lifetime.Dispose(); }
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint session);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint pid);
}
