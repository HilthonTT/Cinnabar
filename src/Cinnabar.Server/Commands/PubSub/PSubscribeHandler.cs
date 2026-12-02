using Cinnabar.Server.Networking;
using Cinnabar.Server.PubSub;

namespace Cinnabar.Server.Commands.PubSub;

/// <summary>
/// <c>PSUBSCRIBE pattern [pattern ...]</c>: subscribes to every channel matching a glob
/// pattern and enters subscribed mode. Replies with one <c>["psubscribe", pattern, count]</c>
/// push per pattern; messages then arrive as <c>["pmessage", pattern, channel, payload]</c>.
/// </summary>
[Command("PSUBSCRIBE", MinArgs = 1, Flags = CommandFlags.PubSub, Group = "pubsub", Syntax = "pattern [pattern ...]")]
internal sealed class PSubscribeHandler(PubSubBroker broker) : ICommandHandler
{
    public ValueTask<Reply> ExecuteAsync(Command command, ClientSession session, CancellationToken cancellationToken)
    {
        // Outside EXEC each confirmation is queued on the session's push stream while the
        // broker lock is held, so a message published right after the subscription cannot
        // overtake it.
        bool direct = !session.IsExecuting && session.CanPush;
        var replies = new List<Reply>();
        foreach (string pattern in command.Arguments)
        {
            broker.PatternSubscribe(session, pattern, count =>
            {
                Reply reply = SubscribeHandler.PushReply("psubscribe", pattern, count);
                if (!direct || !session.TryPushReply(reply.Bytes))
                {
                    replies.Add(reply);
                }
            });
        }

        return ValueTask.FromResult(Reply.Sequence(replies));
    }
}
