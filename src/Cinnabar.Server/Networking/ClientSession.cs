using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Cinnabar.Server.Commands;
using Cinnabar.Storage;

namespace Cinnabar.Server.Networking;

/// <summary>
/// Per-connection state: authentication, MULTI queue, pub/sub subscriptions, and a
/// serialised write path to the socket.
/// </summary>
/// <remarks>
/// Several producers write to one socket: command replies, pub/sub pushes, and (for replica
/// connections) the replication stream. All writes go through <see cref="SendAsync"/>, which
/// serialises them so frames never interleave. Once the session has received a push, command
/// replies go through the same ordered queue as pushes (<see cref="SendReplyAsync"/>), so a
/// message queued before an UNSUBSCRIBE reply can never be written after it and be mistaken
/// for the reply to the next command.
/// </remarks>
internal sealed class ClientSession : IAsyncDisposable
{
    /// <summary>
    /// Most pub/sub bytes that may wait for a subscriber that is not reading, like Redis's
    /// <c>client-output-buffer-limit pubsub 32mb</c>. A subscriber past it is disconnected.
    /// </summary>
    public const long MaxPendingPushBytes = 32L * 1024 * 1024;

    /// <summary>Most commands one MULTI may queue.</summary>
    public const int MaxQueuedCommands = 100_000;

    /// <summary>Most bytes of arguments one MULTI may queue.</summary>
    public const long MaxQueuedBytes = 512L * 1024 * 1024;

    private static long s_nextId;

    private readonly Socket? _socket;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _closed = new();
    private readonly Lock _pushLock = new();
    private readonly List<Command> _queuedCommands = [];
    private Channel<Outgoing>? _pushChannel;
    private Task? _pushLoop;
    private long _pendingPushBytes;
    private long _queuedBytes;
    private int _disposed;

    /// <summary>Creates a session for an accepted socket.</summary>
    public ClientSession(Socket? socket, bool requiresAuthentication)
    {
        _socket = socket;
        Id = Interlocked.Increment(ref s_nextId);
        IsAuthenticated = !requiresAuthentication;
        RemoteAddress = (socket?.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "local";
    }

    /// <summary>
    /// Creates the internal session that applies the replication stream on a replica. It has
    /// no socket, is always authenticated, and may write even though the server is read-only.
    /// </summary>
    public static ClientSession ForReplicationLink() => new(socket: null, requiresAuthentication: false)
    {
        IsReplicationLink = true,
    };

    /// <summary>Unique, increasing session ID.</summary>
    public long Id { get; }

    /// <summary>Client IP address, used for per-IP limits.</summary>
    public string RemoteAddress { get; }

    /// <summary>Optional name set with <c>CLIENT SETNAME</c>.</summary>
    public string? Name { get; set; }

    /// <summary>Whether AUTH succeeded (or no password is configured).</summary>
    public bool IsAuthenticated { get; set; }

    /// <summary>This session applies commands received from our master.</summary>
    public bool IsReplicationLink { get; private init; }

    /// <summary>The peer is a replica that completed PSYNC with us.</summary>
    public bool IsReplica { get; set; }

    /// <summary>Replication offset right after this client's latest write; WAIT waits for it.</summary>
    public long LastWriteOffset { get; set; }

    /// <summary>Cancelled when the session is closed.</summary>
    public CancellationToken Closed => _closed.Token;

    /// <summary>Inside MULTI.</summary>
    public bool InTransaction { get; private set; }

    /// <summary>Set when a command was rejected while queueing; EXEC then aborts.</summary>
    public bool TransactionFailed { get; set; }

    /// <summary>EXEC is running the queued commands; blocking commands must not block.</summary>
    public bool IsExecuting { get; set; }

    /// <summary>Starts a transaction.</summary>
    public void BeginTransaction()
    {
        InTransaction = true;
        TransactionFailed = false;
        _queuedCommands.Clear();
        _queuedBytes = 0;
    }

    /// <summary>
    /// Queues a command for EXEC.
    /// </summary>
    /// <returns>
    /// <see langword="false"/>, queueing nothing, when the transaction would exceed
    /// <see cref="MaxQueuedCommands"/> or <see cref="MaxQueuedBytes"/>.
    /// </returns>
    public bool TryEnqueue(Command command)
    {
        long size = command.Name.Length + command.Arguments.Sum(a => (long)a.Length);
        if (_queuedCommands.Count >= MaxQueuedCommands || _queuedBytes + size > MaxQueuedBytes)
        {
            return false;
        }

        _queuedCommands.Add(command);
        _queuedBytes += size;
        return true;
    }

    /// <summary>Ends the transaction and returns the queued commands.</summary>
    public IReadOnlyList<Command> EndTransaction()
    {
        Command[] commands = [.. _queuedCommands];
        _queuedCommands.Clear();
        _queuedBytes = 0;
        InTransaction = false;
        TransactionFailed = false;
        return commands;
    }

    /// <summary>Keys watched with WATCH, and the version each had at the time.</summary>
    public Dictionary<string, long> WatchedKeys { get; } = new(StringComparer.Ordinal);

    /// <summary>Ends every WATCH (after EXEC, DISCARD, UNWATCH, or on disconnect).</summary>
    public void UnwatchAll(Keyspace keyspace)
    {
        foreach (string key in WatchedKeys.Keys)
        {
            keyspace.Unwatch(key);
        }

        WatchedKeys.Clear();
    }

    /// <summary>Channels this session is subscribed to.</summary>
    public HashSet<string> Channels { get; } = new(StringComparer.Ordinal);

    /// <summary>Glob patterns this session is subscribed to (PSUBSCRIBE).</summary>
    public HashSet<string> Patterns { get; } = new(StringComparer.Ordinal);

    /// <summary>Channels plus patterns: the count reported in subscribe and unsubscribe replies.</summary>
    public int SubscriptionCount => Channels.Count + Patterns.Count;

    /// <summary>
    /// In subscribed mode only (P)(UN)SUBSCRIBE, PING and QUIT are allowed. Mode ends when the
    /// last channel and pattern are unsubscribed.
    /// </summary>
    public bool InSubscribedMode => SubscriptionCount > 0;

    /// <summary>
    /// Queues a pushed message (pub/sub) without blocking the publisher. A background loop
    /// writes queued pushes to the socket in order.
    /// </summary>
    /// <returns><see langword="false"/> if the session is closed.</returns>
    /// <remarks>
    /// A subscriber that stops reading would otherwise make the server hold every message
    /// published to it; once more than <see cref="MaxPendingPushBytes"/> are waiting, the
    /// session is closed instead.
    /// </remarks>
    public bool TryPush(byte[] payload) => TryEnqueuePush(payload, isReply: false);

    /// <summary>
    /// Queues a command reply on the push stream, in order with pushes. SUBSCRIBE uses this
    /// for its confirmations, so that a message published right after the subscription took
    /// effect cannot reach the client before the confirmation.
    /// </summary>
    /// <returns><see langword="false"/> if the session has no socket or is closed.</returns>
    public bool TryPushReply(ReadOnlyMemory<byte> reply) => TryEnqueuePush(reply, isReply: true);

    /// <summary>Whether this session writes to a socket, so it can use <see cref="TryPushReply"/>.</summary>
    public bool CanPush => _socket is not null && Volatile.Read(ref _disposed) == 0;

    private bool TryEnqueuePush(ReadOnlyMemory<byte> payload, bool isReply)
    {
        if (_socket is null || Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        if (Interlocked.Add(ref _pendingPushBytes, payload.Length) > MaxPendingPushBytes)
        {
            Interlocked.Add(ref _pendingPushBytes, -payload.Length);
            Close();
            return false;
        }

        lock (_pushLock)
        {
            if (_pushChannel is null)
            {
                _pushChannel = Channel.CreateUnbounded<Outgoing>(new UnboundedChannelOptions { SingleReader = true });
                _pushLoop = Task.Run(() => PushLoopAsync(_pushChannel.Reader));
            }

            if (_pushChannel.Writer.TryWrite(new Outgoing(payload, Sent: null, IsReply: isReply)))
            {
                return true;
            }

            Interlocked.Add(ref _pendingPushBytes, -payload.Length);
            return false;
        }
    }

    /// <summary>
    /// Asks the connection to close, without waiting. Used to drop a client whose output
    /// buffer grew past its limit; the connection loop then ends and disposes the session.
    /// </summary>
    public void Close()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            // Callbacks run on the thread pool, not on the caller (often a publisher holding a lock).
            _ = _closed.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // Disposed concurrently.
        }
    }

    /// <summary>
    /// Writes a command reply, in order with pushes queued before it. Completes once the reply
    /// is on the socket, so a client that does not read applies back-pressure as before.
    /// </summary>
    public async ValueTask SendReplyAsync(ReadOnlyMemory<byte> reply, CancellationToken cancellationToken = default)
    {
        Channel<Outgoing>? channel;
        lock (_pushLock)
        {
            channel = _pushChannel;
        }

        if (channel is null)
        {
            await SendAsync(reply, cancellationToken);
            return;
        }

        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!channel.Writer.TryWrite(new Outgoing(reply, sent)))
        {
            return; // Closed.
        }

        using (Closed.Register(() => sent.TrySetCanceled()))
        {
            await sent.Task.WaitAsync(cancellationToken);
        }
    }

    private async Task PushLoopAsync(ChannelReader<Outgoing> reader)
    {
        try
        {
            await foreach (Outgoing item in reader.ReadAllAsync(Closed))
            {
                // A push that was queued before the last UNSUBSCRIBE took effect would be read
                // as a command reply by a client that has left subscribed mode.
                if (item.Sent is null && !item.IsReply && !InSubscribedMode)
                {
                    Interlocked.Add(ref _pendingPushBytes, -item.Payload.Length);
                    continue;
                }

                try
                {
                    await SendAsync(item.Payload, Closed);
                    item.Sent?.TrySetResult();
                }
                catch (Exception e)
                {
                    item.Sent?.TrySetException(e);
                    throw;
                }
                finally
                {
                    if (item.Sent is null)
                    {
                        Interlocked.Add(ref _pendingPushBytes, -item.Payload.Length);
                    }
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Session closed.
        }
        finally
        {
            // Nothing writes this session's output any more: stop accepting writes and close
            // the session, or a reply queued later would wait for a loop that is gone.
            lock (_pushLock)
            {
                _pushChannel?.Writer.TryComplete();
            }

            Close();
            while (reader.TryRead(out Outgoing left))
            {
                if (left.Sent is null)
                {
                    Interlocked.Add(ref _pendingPushBytes, -left.Payload.Length);
                }

                left.Sent?.TrySetCanceled();
            }
        }
    }

    /// <summary>A queued write: a pub/sub push, or a command reply whose writer awaits <paramref name="Sent"/>.</summary>
    private readonly record struct Outgoing(ReadOnlyMemory<byte> Payload, TaskCompletionSource? Sent, bool IsReply = false);

    /// <summary>Writes bytes to the socket. Safe to call from several threads.</summary>
    public async ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (_socket is null || data.IsEmpty)
        {
            return;
        }

        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            while (!data.IsEmpty)
            {
                int sent = await _socket.SendAsync(data, SocketFlags.None, cancellationToken);
                data = data[sent..];
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// Returns a token that is cancelled when the peer disconnects. Blocking commands use it
    /// so a client that hangs up while waiting does not leave a waiter behind.
    /// </summary>
    /// <remarks>
    /// The connection loop does not read while a command runs, so disconnection is detected by
    /// polling the socket: readable with zero bytes available means the peer closed it.
    /// </remarks>
    public DisconnectWatch WatchForDisconnect(CancellationToken cancellationToken) =>
        new(this, cancellationToken);

    private bool IsPeerClosed()
    {
        try
        {
            return _socket is not null && _socket.Poll(0, SelectMode.SelectRead) && _socket.Available == 0;
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            return true;
        }
    }

    /// <summary>Closes the socket and stops background work. Idempotent.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _closed.CancelAsync();

        lock (_pushLock)
        {
            _pushChannel?.Writer.TryComplete();
        }

        if (_pushLoop is not null)
        {
            await _pushLoop;
        }

        try
        {
            _socket?.Shutdown(SocketShutdown.Both);
        }
        catch (SocketException)
        {
            // Already closed by the peer.
        }

        _socket?.Dispose();
        _closed.Dispose();
    }

    /// <summary>A cancellation scope that fires when the client disconnects.</summary>
    public sealed class DisconnectWatch : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly ITimer? _timer;

        internal DisconnectWatch(ClientSession session, CancellationToken cancellationToken)
        {
            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Closed);
            if (session._socket is not null)
            {
                _timer = TimeProvider.System.CreateTimer(
                    _ =>
                    {
                        try
                        {
                            if (session.IsPeerClosed())
                            {
                                _cts.Cancel();
                            }
                        }
                        catch (ObjectDisposedException)
                        {
                            // The watch was disposed while the timer fired.
                        }
                    },
                    null,
                    TimeSpan.FromMilliseconds(100),
                    TimeSpan.FromMilliseconds(100));
            }
        }

        /// <summary>Cancelled when the client disconnects or the outer token is cancelled.</summary>
        public CancellationToken Token => _cts.Token;

        /// <inheritdoc />
        public void Dispose()
        {
            _timer?.Dispose();
            _cts.Dispose();
        }
    }
}
