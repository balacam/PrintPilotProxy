using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;

namespace PrintPilotProxy.Infrastructure.Ipc;

/// <summary>
/// Local-only management endpoint for the Windows Service. The pipe ACL grants
/// access to authenticated users, while message dispatch validates client identity
/// and privilege levels for mutating commands.
/// </summary>
public sealed class NamedPipeIpcServer : IIpcServer, IAsyncDisposable
{
    public const string PipeName = "PrintPilotProxy";
    private const int MaxConcurrentConnections = IpcConnectionHandler.MaxConcurrentConnections;
    private readonly SemaphoreSlim _connectionBudget = new(MaxConcurrentConnections, MaxConcurrentConnections);

    private readonly ILogger<NamedPipeIpcServer> _logger;
    private CancellationTokenSource? _cts;
    private Task? _serverTask;

    public event Func<IpcMessage, Task<IpcMessage>>? MessageReceived;

    public NamedPipeIpcServer(ILogger<NamedPipeIpcServer>? logger = null)
    {
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<NamedPipeIpcServer>.Instance;
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_cts is not null)
        {
            return Task.CompletedTask;
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _serverTask = Task.Run(() => ServerLoopAsync(_cts.Token), CancellationToken.None);
        _logger.LogInformation("IPC server started on local pipe {PipeName}.", PipeName);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_cts is null)
        {
            return;
        }

        _cts.Cancel();
        try
        {
            if (_serverTask is not null)
            {
                await _serverTask.WaitAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal service shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error stopping the IPC server.");
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            _serverTask = null;
            _logger.LogInformation("IPC server stopped.");
        }
    }

    private async Task ServerLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var stream = CreateSecureServerStream();
                await stream.WaitForConnectionAsync(cancellationToken);

                if (!await _connectionBudget.WaitAsync(0, cancellationToken))
                {
                    _logger.LogWarning("IPC connection budget ({Max}) exhausted; rejecting a client.", MaxConcurrentConnections);
                    await stream.DisposeAsync();
                    continue;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await using (stream)
                        {
                            await HandleConnectionAsync(stream, cancellationToken);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // Normal client disconnect or service shutdown
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error handling IPC client connection.");
                    }
                    finally
                    {
                        _connectionBudget.Release();
                    }
                }, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in IPC server loop.");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    // The protocol loop (framing, size limit, idle timeout, identity attachment) is shared with the Unix domain socket
    // server; only the caller identity comes from the pipe.
    private Task HandleConnectionAsync(NamedPipeServerStream stream, CancellationToken cancellationToken)
        => IpcConnectionHandler.RunAsync(
            stream,
            () => stream.IsConnected,
            () => ResolveCallerIdentity(stream),
            () => MessageReceived,
            _logger,
            cancellationToken);

    private IpcClientIdentity ResolveCallerIdentity(NamedPipeServerStream stream)
    {
        if (!OperatingSystem.IsWindows())
        {
            return IpcClientIdentity.Unknown;
        }

        return ResolveWindowsCallerIdentity(stream);
    }

    [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr TokenHandle, uint TokenInformationClass, out uint TokenInformation, uint TokenInformationLength, out uint ReturnLength);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal IpcClientIdentity ResolveWindowsCallerIdentity(NamedPipeServerStream stream)
    {
        try
        {
            // Run stream.RunAsClient on an isolated ExecutionContext so WindowsIdentity impersonation state
            // cannot leak into subsequent async continuations of the privileged LocalSystem IPC handler.
            IpcClientIdentity? identity = null;
            Exception? captured = null;
            using var completed = new ManualResetEventSlim(false);
            using (ExecutionContext.SuppressFlow())
            {
                ThreadPool.UnsafeQueueUserWorkItem(_ =>
                {
                    try
                    {
                        stream.RunAsClient(() =>
                        {
                            using var windowsIdentity = WindowsIdentity.GetCurrent();
                            var userSid = windowsIdentity.User?.Value ?? string.Empty;
                            var name = windowsIdentity.Name;
                            var isSystem = windowsIdentity.User?.IsWellKnown(WellKnownSidType.LocalSystemSid) == true;
                            var isAdmin = new WindowsPrincipal(windowsIdentity).IsInRole(WindowsBuiltInRole.Administrator);
                            var isInteractive = windowsIdentity.User?.IsWellKnown(WellKnownSidType.InteractiveSid) == true
                                             || windowsIdentity.Groups?.Any(g => (g as SecurityIdentifier)?.IsWellKnown(WellKnownSidType.InteractiveSid) == true) == true;

                            var activeConsoleSessionId = QueryActiveConsoleSessionId();

                            int callerSessionId = System.Diagnostics.Process.GetCurrentProcess().SessionId;
                            try
                            {
                                uint tokenSessionId = 0;
                                if (GetTokenInformation(windowsIdentity.AccessToken.DangerousGetHandle(), 12, out tokenSessionId, 4, out uint returnLength))
                                {
                                    callerSessionId = (int)tokenSessionId;
                                }
                            }
                            catch { }

                            bool isActiveConsoleUser = IsActiveConsoleSession(callerSessionId, activeConsoleSessionId) || isSystem || isAdmin;

                            identity = new IpcClientIdentity
                            {
                                UserSid = userSid,
                                Name = string.IsNullOrWhiteSpace(name) ? "DesktopUser" : name,
                                SessionId = callerSessionId,
                                IsLocalSystem = isSystem,
                                IsAdministrator = isAdmin,
                                IsInteractiveUser = isInteractive,
                                IsActiveConsoleUser = isActiveConsoleUser
                            };
                        });
                    }
                    catch (Exception ex)
                    {
                        captured = ex;
                    }
                    finally
                    {
                        completed.Set();
                    }
                }, null);
            }

            completed.Wait();
            if (captured is not null)
            {
                throw captured;
            }

            return identity ?? IpcClientIdentity.Unknown;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not resolve IPC client identity; assigning default unknown context.");
            return IpcClientIdentity.Unknown;
        }
    }

    internal const uint NoActiveConsoleSession = 0xFFFFFFFF;

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static uint QueryActiveConsoleSessionId() => WTSGetActiveConsoleSessionId();

    internal static bool IsActiveConsoleSession(int callerSessionId, uint activeConsoleSessionId)
        => callerSessionId > 0
           && activeConsoleSessionId != NoActiveConsoleSession
           && (uint)callerSessionId == activeConsoleSessionId;

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    private NamedPipeServerStream CreateSecureServerStream()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("The PrintPilotProxy management pipe is implemented for Windows only.");
        }

        try
        {
            var pipeSecurity = new PipeSecurity();
            pipeSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            // The management pipe is local only (PROXY-007): refuse anything that arrives over the network (SMB),
            // even from an authenticated account. A deny entry wins over the allow entries below.
            pipeSecurity.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl,
                AccessControlType.Deny));

            // LocalSystem and BuiltinAdministrators require FullControl (which includes PipeAccessRights.CreateNewInstance)
            pipeSecurity.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
            pipeSecurity.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                PipeAccessRights.FullControl,
                AccessControlType.Allow));

            // Clients may connect; only the service/admin may create server instances.
            pipeSecurity.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                PipeAccessRights.ReadWrite,
                AccessControlType.Allow));

            return NamedPipeServerStreamAcl.Create(
                PipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                inBufferSize: 4096,
                outBufferSize: 4096,
                pipeSecurity);
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogError(ex, "Cannot create management pipe with the required ACL. IPC remains unavailable.");
            throw;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
