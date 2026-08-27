using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace Stampezi.Service;

/// <summary>
/// Named-pipe fan-out to Stampezi.Notifier. One line of JSON per event; the notifier
/// reads lines. Accepts several clients (fast user switching, notifier restarts).
/// </summary>
public sealed class PipeServerService(
    ServiceEvents events,
    ILogger<PipeServerService> logger) : BackgroundService
{
    public const string PipeName = "stampezi-events";
    private const int MaxClients = 4;

    private readonly ConcurrentDictionary<Guid, Client> _clients = new();

    // Uptime ticks, not wall clock, so a clock change can't fake a long idle period.
    private long _noClientsSinceTicks = Environment.TickCount64;

    public bool HasClient => !_clients.IsEmpty;

    /// <summary>How long the pipe has had no notifier attached; Zero while one is connected.</summary>
    public TimeSpan TimeWithoutClient => HasClient
        ? TimeSpan.Zero
        : TimeSpan.FromMilliseconds(Environment.TickCount64 - Interlocked.Read(ref _noClientsSinceTicks));

    private sealed record Client(NamedPipeServerStream Stream, StreamWriter Writer, SemaphoreSlim WriteGate);

    /// <summary>
    /// Serializes the payload to one line of JSON and writes it to every connected client.
    /// Safe to call from any thread; a dead client is dropped, not thrown.
    /// </summary>
    public void BroadcastEvent(object payload)
    {
        var line = JsonSerializer.Serialize(payload);
        foreach (var (id, client) in _clients)
            _ = SendAsync(id, client, line);
    }

    private async Task SendAsync(Guid id, Client client, string line)
    {
        await client.WriteGate.WaitAsync();
        try
        {
            await client.Writer.WriteLineAsync(line);
            await client.Writer.FlushAsync();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // Notifier closed or the session ended. Drop it; it will reconnect.
            logger.LogDebug("Pipe client {ClientId} went away.", id);
            Drop(id);
        }
        finally
        {
            client.WriteGate.Release();
        }
    }

    private void Drop(Guid id)
    {
        if (!_clients.TryRemove(id, out var client)) return;
        if (_clients.IsEmpty) Interlocked.Exchange(ref _noClientsSinceTicks, Environment.TickCount64);

        try
        {
            client.Writer.Dispose();
            client.Stream.Dispose();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // Already gone.
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        events.FileArrived += OnFileArrived;
        events.LicenseWarning += OnLicenseWarning;
        events.LicenseExpired += OnLicenseExpired;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await AcceptOneAsync(stoppingToken);
                }
                // Anything at all once we are stopping: cancellation surfaces here as
                // OperationCanceled, ObjectDisposed or IOException depending on which layer
                // noticed first, and all three mean the same thing.
                catch (Exception) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception e)
                {
                    logger.LogWarning(e, "Pipe listener failed; retrying in 5s.");
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
            }
        }
        finally
        {
            events.FileArrived -= OnFileArrived;
            events.LicenseWarning -= OnLicenseWarning;
            events.LicenseExpired -= OnLicenseExpired;
            foreach (var id in _clients.Keys) Drop(id);
        }
    }

    /// <summary>
    /// The service runs as LocalSystem, the notifier as the logged-in user, so authenticated
    /// users need read/write. The identity we run under also needs CreateNewInstance, or the
    /// *second* server instance fails with UnauthorizedAccessException and only one notifier
    /// can ever connect. Clients deliberately do not get that right — otherwise any user
    /// could open a rogue instance of this pipe name and answer as the service.
    /// </summary>
    private static PipeSecurity BuildPipeSecurity()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            WindowsIdentity.GetCurrent().User!,
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        return security;
    }

    private async Task AcceptOneAsync(CancellationToken stoppingToken)
    {
        var security = BuildPipeSecurity();

        var stream = NamedPipeServerStreamAcl.Create(
            PipeName,
            PipeDirection.InOut,
            MaxClients,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.WriteThrough,
            inBufferSize: 0,
            outBufferSize: 4096,
            security);

        try
        {
            // Cancelling the token does not reliably break an overlapped ConnectNamedPipe;
            // disposing the stream does. The registration is scoped to the wait, so once a
            // notifier is connected the handle is the client's problem again.
            await using (stoppingToken.Register(
                static state => ((NamedPipeServerStream)state!).Dispose(), stream))
            {
                await stream.WaitForConnectionAsync(stoppingToken);
            }
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }

        var id = Guid.NewGuid();
        var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = false,
        };
        _clients[id] = new Client(stream, writer, new SemaphoreSlim(1, 1));
        logger.LogInformation("Notifier connected ({Count} client(s)).", _clients.Count);

        // Watch for disconnect in the background so this loop returns to accepting.
        _ = WatchAsync(id, stream, stoppingToken);
    }

    /// <summary>A client that closes its end shows up as EOF on read, not on write.</summary>
    private async Task WatchAsync(Guid id, NamedPipeServerStream stream, CancellationToken stoppingToken)
    {
        var buffer = new byte[1];
        try
        {
            while (await stream.ReadAsync(buffer, stoppingToken) > 0)
            {
                // The notifier does not send commands; anything it writes is ignored.
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Falls through to Drop.
        }

        logger.LogInformation("Notifier disconnected.");
        Drop(id);
    }

    private void OnFileArrived(string fullPath) => BroadcastEvent(EventPayloads.FileArrived(fullPath));

    private void OnLicenseWarning(int daysLeft, DateTimeOffset expiresAt) =>
        BroadcastEvent(EventPayloads.LicenseWarning(daysLeft, expiresAt));

    // The reason string stays in the service log: the agreed payload carries only the type.
    private void OnLicenseExpired(string reason) => BroadcastEvent(EventPayloads.LicenseExpired());
}
