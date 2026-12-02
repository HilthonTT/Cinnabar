using System.Net.Sockets;
using System.Threading.Channels;
using Cinnabar.Server.Networking;
using Microsoft.Extensions.Logging;

namespace Cinnabar.Server.Replication;

/// <summary>
/// A replica connected to this master. Propagated commands are queued per replica and sent
/// in order by a background loop, so a slow replica never blocks writers.
/// </summary>
internal sealed class ConnectedReplica(ClientSession session, long startOffset, ILogger logger)
{
    /// <summary>
    /// Most bytes that may wait for a replica that is not reading, like Redis's
    /// <c>client-output-buffer-limit replica 256mb</c>. A replica past it is disconnected
    /// (it reconnects and resynchronises), so a peer that sends PSYNC and never reads cannot
    /// make the master keep every write in memory.
    /// </summary>
    public const long MaxPendingBytes = 256L * 1024 * 1024;

    private long _pendingBytes;

    private readonly Channel<byte[]> _queue =
        Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });

    // Nothing is acknowledged until the replica has loaded the snapshot and sent REPLCONF ACK;
    // starting at the snapshot offset would let WAIT count a replica that is still loading.
    private long _ackOffset;
    private Task? _sendLoop;
    private volatile bool _stopped;

    /// <summary>The replica's connection.</summary>
    public ClientSession Session { get; } = session;

    /// <summary>The master offset at which this replica's snapshot was taken.</summary>
    public long StartOffset { get; } = startOffset;

    /// <summary>The highest offset the replica has confirmed with <c>REPLCONF ACK</c>.</summary>
    public long AckOffset => Interlocked.Read(ref _ackOffset);

    /// <summary>Records an acknowledgement; offsets only move forward.</summary>
    public void Acknowledge(long offset)
    {
        long current;
        do
        {
            current = Interlocked.Read(ref _ackOffset);
            if (offset <= current)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref _ackOffset, offset, current) != current);
    }

    /// <summary>Queues encoded commands for this replica, or drops the replica if it is too far behind.</summary>
    public void Enqueue(byte[] payload)
    {
        if (Interlocked.Add(ref _pendingBytes, payload.Length) > MaxPendingBytes)
        {
            if (_queue.Writer.TryComplete())
            {
                logger.LogWarning(
                    "Replica {SessionId} is more than {Limit} bytes behind; disconnecting it.",
                    Session.Id,
                    MaxPendingBytes);
                Session.Close();
            }

            return;
        }

        _queue.Writer.TryWrite(payload);
    }

    /// <summary>Starts sending queued commands. Call after the snapshot has been sent.</summary>
    public void Start() => _sendLoop ??= Task.Run(SendLoopAsync);

    /// <summary>
    /// Stops sending, dropping whatever is still queued, and completes once the send loop has
    /// finished its current write. Commands are written whole, so the stream stays framed and
    /// another stream (a new full sync) can follow on the same socket.
    /// </summary>
    public Task StopAsync()
    {
        _stopped = true;
        _queue.Writer.TryComplete();
        return _sendLoop ?? Task.CompletedTask;
    }

    private async Task SendLoopAsync()
    {
        try
        {
            await foreach (byte[] payload in _queue.Reader.ReadAllAsync(Session.Closed))
            {
                if (_stopped)
                {
                    break;
                }

                await Session.SendAsync(payload, Session.Closed);
                Interlocked.Add(ref _pendingBytes, -payload.Length);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            logger.LogInformation("Stopped streaming to replica {SessionId}: {Reason}", Session.Id, e.Message);
        }
    }
}
