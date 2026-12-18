using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Core;
using Microsoft.Extensions.Logging;

internal sealed record IpcCallerContext(string? Sid, bool IsAdmin);

internal sealed class IpcServer(
    Func<IpcRequest, IpcCallerContext, CancellationToken, Task<IpcResponse>> handler,
    ILogger logger)
{
    private const int MaxConcurrentClients = 8;
    private readonly SemaphoreSlim concurrency = new(MaxConcurrentClients, MaxConcurrentClients);

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        var security = BuildPipeSecurity();
        while (!stoppingToken.IsCancellationRequested)
        {
            await concurrency.WaitAsync(stoppingToken);
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = NamedPipeServerStreamAcl.Create(
                    IpcTransport.PipeName,
                    PipeDirection.InOut,
                    MaxConcurrentClients,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    0,
                    0,
                    security);
                await pipe.WaitForConnectionAsync(stoppingToken);
                var connected = pipe;
                pipe = null;
                _ = Task.Run(() => HandleClientAsync(connected, stoppingToken), CancellationToken.None);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                concurrency.Release();
                if (pipe is not null) await pipe.DisposeAsync();
                break;
            }
            catch (Exception ex)
            {
                concurrency.Release();
                if (pipe is not null) await pipe.DisposeAsync();
                logger.LogError(ex, "IPC pipe accept error");
                await Task.Delay(250, stoppingToken);
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken stoppingToken)
    {
        try
        {
            await using (pipe)
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                readCts.CancelAfter(TimeSpan.FromSeconds(5));
                IpcRequest? request;
                try
                {
                    request = await IpcTransport.ReadFrameAsync<IpcRequest>(pipe, readCts.Token);
                }
                catch (Exception ex) when (ex is InvalidDataException or JsonException or EndOfStreamException or OperationCanceledException)
                {
                    await TryWriteErrorAsync(pipe, "InvalidRequest", ex.Message, stoppingToken);
                    return;
                }
                if (request is null) return;
                if (request.ProtocolVersion != IpcTransport.ProtocolVersion)
                {
                    await TryWriteErrorAsync(
                        pipe,
                        "UnsupportedProtocol",
                        $"Unsupported IPC protocol version {request.ProtocolVersion}.",
                        stoppingToken);
                    return;
                }

                string? callerSid = null;
                var callerIsAdmin = false;
                WindowsIdentity? capturedIdentity = null;
                pipe.RunAsClient(() =>
                {
                    capturedIdentity = WindowsIdentity.GetCurrent();
                });
                using (capturedIdentity)
                {
                    if (capturedIdentity is not null)
                    {
                        callerSid = capturedIdentity.User?.Value;
                        var principal = new WindowsPrincipal(capturedIdentity);
                        callerIsAdmin = principal.IsInRole(WindowsBuiltInRole.Administrator) ||
                            capturedIdentity.User?.IsWellKnown(WellKnownSidType.LocalSystemSid) == true;
                    }
                }

                var caller = new IpcCallerContext(callerSid, callerIsAdmin);
                IpcResponse response;
                if (request.Command is not ("GetStatus" or "GetDnsStatus" or "GetPolicy" or "GetConnections" or "GetAdapters") && !caller.IsAdmin)
                {
                    response = new IpcResponse(
                        IpcTransport.ProtocolVersion,
                        false,
                        "AccessDenied",
                        "Administrator privileges are required for this command.");
                }
                else
                {
                    using var execCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    execCts.CancelAfter(TimeSpan.FromSeconds(20));
                    response = await handler(request, caller, execCts.Token);
                }

                using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                writeCts.CancelAfter(TimeSpan.FromSeconds(5));
                await IpcTransport.WriteFrameAsync(pipe, response, writeCts.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            logger.LogWarning(ex, "IPC client stream terminated early");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled IPC client error");
        }
        finally
        {
            concurrency.Release();
        }
    }

    private static async Task TryWriteErrorAsync(
        NamedPipeServerStream pipe,
        string code,
        string message,
        CancellationToken ct)
    {
        try
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            writeCts.CancelAfter(TimeSpan.FromSeconds(3));
            await IpcTransport.WriteFrameAsync(
                pipe,
                new IpcResponse(IpcTransport.ProtocolVersion, false, code, message),
                writeCts.Token);
        }
        catch { }
    }

    private static PipeSecurity BuildPipeSecurity()
    {
        var security = new PipeSecurity();
        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var authUsersSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
        var networkSid = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);

        security.AddAccessRule(new PipeAccessRule(systemSid, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(adminSid, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(authUsersSid, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(networkSid, PipeAccessRights.FullControl, AccessControlType.Deny));
        return security;
    }
}
