using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using AgyClip.Services.RemoteDesktop;

namespace AgyClip.Native.RemoteDesktop;

/// <summary>
/// Same-user, same-session ACL-restricted Named Pipe server bridging `502clip-cli` to `AgentRemoteController`.
/// Only the current Windows user SID and LocalSystem may connect (no Everyone / Users / Network access).
/// </summary>
public sealed class AgentCliServer : IDisposable
{
    private const int MaxServerInstances = 4;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint dwProcessId, out uint pSessionId);

    private readonly Func<string, CancellationToken, Task<string>> _handler;
    private readonly string _pipeName;
    private readonly uint _expectedSessionId;
    private readonly CancellationTokenSource _cts = new();
    private Task? _acceptLoopTask;
    private bool _disposed;

    public AgentCliServer(Func<string, CancellationToken, Task<string>> handler, string? pipeNameOverride = null)
    {
        _handler = handler;
        try { ProcessIdToSessionId(unchecked((uint)Process.GetCurrentProcess().Id), out _expectedSessionId); } catch { }
        _pipeName = string.IsNullOrWhiteSpace(pipeNameOverride)
            ? AgentCliProtocol.GetPipeNameForSession(_expectedSessionId)
            : pipeNameOverride!;
    }

    public void Start()
    {
        if (_disposed || _acceptLoopTask is not null) return;
        _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public static async Task ServeStreamAsync(
        Stream stream,
        Func<string, CancellationToken, Task<string>> handler,
        CancellationToken ct)
    {
        string? req = await AgentCliProtocol.TryReadFrameAsync(stream, ct).ConfigureAwait(false);
        if (req is null) return;

        string resp = await handler(req, ct).ConfigureAwait(false);
        await AgentCliProtocol.WriteFrameAsync(stream, resp, ct).ConfigureAwait(false);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        PipeSecurity security = BuildCurrentUserPipeSecurity();
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    MaxServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    64 * 1024,
                    64 * 1024,
                    security);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                var connected = server;
                server = null;

                _ = Task.Run(async () =>
                {
                    using (connected)
                    {
                        try
                        {
                            if (!VerifySameSessionClient(connected, _expectedSessionId))
                                return;
                            await ServeStreamAsync(connected, _handler, ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) { }
                        catch { }
                    }
                }, ct);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch
            {
                server?.Dispose();
                if (ct.IsCancellationRequested) break;
                try { await Task.Delay(120, ct).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    private static PipeSecurity BuildCurrentUserPipeSecurity()
    {
        var ps = new PipeSecurity();
        ps.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        using var id = WindowsIdentity.GetCurrent();
        if (id.User is not null)
        {
            ps.AddAccessRule(new PipeAccessRule(
                id.User,
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
        }
        return ps;
    }

    private static bool VerifySameSessionClient(NamedPipeServerStream server, uint expectedSessionId)
    {
        try
        {
            IntPtr handle = server.SafePipeHandle.DangerousGetHandle();
            if (!GetNamedPipeClientProcessId(handle, out uint clientPid) || clientPid == 0)
                return false;
            if (!ProcessIdToSessionId(clientPid, out uint clientSession))
                return false;
            return clientSession == expectedSessionId;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch { }
        try { _acceptLoopTask?.Wait(500); } catch { }
        _cts.Dispose();
    }
}
