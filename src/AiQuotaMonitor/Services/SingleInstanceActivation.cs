using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace AiQuotaMonitor.Services;

// One connection = one restore request. No commands or client data are parsed.
// Each reply belongs to its connection, never to a shared reusable acknowledgment.
internal sealed class SingleInstanceActivation : IDisposable
{
    private readonly NamedPipeServerStream _server;
    private readonly CancellationTokenSource _stop = new();
    private readonly LocalDiagnostics _log;
    private int _disposed;
    public Task Completion { get; }
    public bool Ready => !_stop.IsCancellationRequested && !Completion.IsCompleted;
    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint session);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint session);

    private static int CurrentSession()
    {
        using var process = Process.GetCurrentProcess();
        return process.SessionId;
    }

    private static string Name(string user) => $"AiQuotaMonitor.Restore.v1.{CurrentSession()}.{user}";

    public SingleInstanceActivation(string user, Func<Task<bool>> restore, LocalDiagnostics log)
    {
        _log = log;
        _server = new NamedPipeServerStream(Name(user), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, Options | PipeOptions.FirstPipeInstance);
        Completion = Task.Run(() => ListenAsync(restore, _stop.Token));
    }

    public static async Task<bool> RequestAsync(string user, TimeSpan timeout)
    {
        using var limit = new CancellationTokenSource(timeout);
        using var client = new NamedPipeClientStream(".", Name(user), PipeDirection.InOut,
            Options, TokenImpersonationLevel.Identification);
        await client.ConnectAsync(limit.Token).ConfigureAwait(false);
        if (!GetNamedPipeServerSessionId(client.SafePipeHandle, out var id) || id != CurrentSession())
            return false;
        var reply = new byte[1];
        return await client.ReadAsync(reply, limit.Token).ConfigureAwait(false) == 1 && reply[0] == 1;
    }

    // A listener alone is insufficient: a restricted client may be unable to connect.
    internal static async Task<bool> VerifyAsync(Func<Task<bool>> request, LocalDiagnostics log)
    {
        try
        {
            if (await request().ConfigureAwait(false))
            {
                log.Record(Operation.Activation);
                return true;
            }
            log.Record(Operation.Activation, new InvalidOperationException());
        }
        catch (Exception error) { log.Record(Operation.Activation, error); }
        return false;
    }

    private async Task ListenAsync(Func<Task<bool>> restore, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await _server.WaitForConnectionAsync(token).ConfigureAwait(false);
                try
                {
                    if (!GetNamedPipeClientSessionId(_server.SafePipeHandle, out var id) || id != CurrentSession())
                        throw new UnauthorizedAccessException();
                    token.ThrowIfCancellationRequested();
                    // Includes the dispatcher callback in the listener's drain.
                    bool shown = await restore().ConfigureAwait(false);
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                    limit.CancelAfter(TimeSpan.FromSeconds(1));
                    await _server.WriteAsync(new byte[] { shown ? (byte)1 : (byte)0 }, limit.Token).ConfigureAwait(false);
                    // Allow the peer to consume its reply before Disconnect discards unread bytes.
                    await _server.ReadAsync(new byte[1], limit.Token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or OperationCanceledException)
                {
                    if (!token.IsCancellationRequested) _log.Record(Operation.Activation, e);
                }
                finally { _server.Disconnect(); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) { _log.Record(Operation.Activation, e); }
    }

    public void Stop() => _stop.Cancel();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Stop();
        _server.Dispose();
        _stop.Dispose();
    }
}
