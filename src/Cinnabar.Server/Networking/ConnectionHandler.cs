using System.IO.Pipelines;
using System.Net.Sockets;
using Cinnabar.Protocol;
using Cinnabar.Server.Commands;
using Cinnabar.Server.Diagnostics;
using Cinnabar.Server.Security;
using Cinnabar.Storage;
using Microsoft.Extensions.Logging;

namespace Cinnabar.Server.Networking;

/// <summary>
/// Runs one client connection: read a command, dispatch it, write the reply, repeat.
/// Pipelined commands are handled one after another, in order.
/// </summary>
internal sealed class ConnectionHandler(
    CommandDispatcher dispatcher,
    Keyspace keyspace,
    IpGuard ipGuard,
    ServerMetrics metrics,
    ILogger<ConnectionHandler> logger)
{
    public async Task RunAsync(ClientSession session, Socket socket, CancellationToken cancellationToken)
    {
        await using var stream = new NetworkStream(socket, ownsSocket: false);
        PipeReader reader = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Closed);
        CancellationToken token = linked.Token;

        try
        {
            while (!token.IsCancellationRequested)
            {
                RespValue? value;
                try
                {
                    RespReaderOptions options = session.IsAuthenticated
                        ? RespReaderOptions.Server
                        : RespReaderOptions.ServerUnauthenticated;
                    value = await RespReader.ReadAsync(reader, options, token);
                }
                catch (RespProtocolException e)
                {
                    // The stream can't be resynchronised after malformed input; report and close.
                    logger.LogDebug("Client {SessionId} sent malformed RESP: {Reason}", session.Id, e.Message);
                    await session.SendReplyAsync(RespEncoder.Error($"ERR Protocol error: {e.Message}"), token);
                    return;
                }

                if (value is null)
                {
                    return; // Clean disconnect.
                }

                if (!Command.TryCreate(value, out Command? command))
                {
                    if (value.Type == RespType.Array && value.Elements is { Count: 0 })
                    {
                        continue; // Empty inline line.
                    }

                    await session.SendReplyAsync(RespEncoder.Error("ERR Protocol error: expected an array of bulk strings"), token);
                    continue;
                }

                // A replica's REPLCONF ACKs are not client traffic, and an error reply written to
                // its connection would land in its replication stream. Only REPLCONF is exempt:
                // anything else a replica connection sends is limited like any client's.
                bool replicaAck = session.IsReplica && command.Name.Equals("REPLCONF", StringComparison.OrdinalIgnoreCase);
                if (!replicaAck && !ipGuard.TryConsumeCommand(session.RemoteAddress))
                {
                    metrics.RateLimitedTotal.Inc();
                    await session.SendReplyAsync(RespEncoder.Error("ERR max number of commands per second exceeded"), token);
                    continue;
                }

                if (logger.IsEnabled(LogLevel.Trace))
                {
                    logger.LogTrace("[{SessionId}] {Command}", session.Id, command);
                }

                Reply reply = await dispatcher.DispatchAsync(command, session, token);
                await session.SendReplyAsync(reply.Bytes, token);

                if (reply.CloseConnection)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Server shutting down or session closed.
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
        {
            logger.LogDebug("Client {SessionId} connection dropped: {Reason}", session.Id, e.Message);
        }
        finally
        {
            session.UnwatchAll(keyspace);
            await reader.CompleteAsync();
        }
    }
}
