using Cinnabar.Server.Networking;
using Cinnabar.Storage;

namespace Cinnabar.Server.Commands.Strings;

/// <summary>
/// <c>SET key value [NX | XX] [GET] [EX seconds | PX milliseconds | EXAT unix-seconds | PXAT unix-milliseconds | KEEPTTL]</c>
/// </summary>
/// <remarks>
/// Replies OK, or nil when NX/XX prevented the write; with GET, the previous value (or nil) instead. SET replaces a value of any type.
/// Expiries are replicated as absolute <c>PXAT</c> times so replicas expire keys at the same moment.
/// </remarks>
[Command("SET", MinArgs = 2, Flags = CommandFlags.Write, Group = "string",
    Syntax = "key value [NX | XX] [GET] [EX seconds | PX milliseconds | EXAT unix-time-seconds | PXAT unix-time-milliseconds | KEEPTTL]")]
internal sealed class SetHandler(Keyspace keyspace, TimeProvider timeProvider) : ICommandHandler
{
    private const string InvalidExpireTime = "ERR invalid expire time in 'set' command";

    public ValueTask<Reply> ExecuteAsync(Command command, ClientSession session, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Execute(command));

    private Reply Execute(Command command)
    {
        string key = command[0];
        string value = command[1];
        SetCondition condition = SetCondition.Always;
        long? expiresAtMs = null;
        bool keepTtl = false;
        bool get = false;
        string? expireOption = null;
        long nowMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();

        for (int i = 2; i < command.Count; i++)
        {
            string option = command[i];
            bool hasValue = i + 1 < command.Count;

            // Like Redis, an option may be repeated (the last one wins); only conflicting
            // options are a syntax error.
            if (Arguments.Is(option, "NX") && condition != SetCondition.IfExists)
            {
                condition = SetCondition.IfNotExists;
            }
            else if (Arguments.Is(option, "XX") && condition != SetCondition.IfNotExists)
            {
                condition = SetCondition.IfExists;
            }
            else if (Arguments.Is(option, "GET"))
            {
                get = true;
            }
            else if (Arguments.Is(option, "KEEPTTL") && expireOption is null)
            {
                keepTtl = true;
            }
            else if (hasValue && !keepTtl &&
                     (Arguments.Is(option, "EX") || Arguments.Is(option, "PX") ||
                      Arguments.Is(option, "EXAT") || Arguments.Is(option, "PXAT")) &&
                     (expireOption is null || Arguments.Is(option, expireOption)))
            {
                expireOption = option;
                long amount = Arguments.ParseLong(command[++i]);
                if (amount <= 0)
                {
                    return Reply.Error(InvalidExpireTime);
                }

                Int128 absolute = option.ToUpperInvariant() switch
                {
                    "EX" => nowMs + ((Int128)amount * 1000),
                    "PX" => nowMs + (Int128)amount,
                    "EXAT" => (Int128)amount * 1000,
                    _ => amount,
                };

                if (absolute > long.MaxValue)
                {
                    return Reply.Error(InvalidExpireTime);
                }

                expiresAtMs = (long)absolute;
            }
            else
            {
                return Reply.Error(Arguments.SyntaxError);
            }
        }

        if (get)
        {
            return ExecuteWithGet(key, value, expiresAtMs, keepTtl, condition, nowMs);
        }

        if (expiresAtMs is { } at && at <= nowMs)
        {
            // An absolute time in the past: the key is written and immediately gone, like Redis.
            bool exists = keyspace.Exists(key);
            if ((condition == SetCondition.IfNotExists && exists) || (condition == SetCondition.IfExists && !exists))
            {
                return Reply.NullBulkString.WithoutPropagation();
            }

            keyspace.Delete(key);
            return Reply.Ok.WithPropagation(new Command("DEL", key));
        }

        if (!keyspace.SetStringExpiringAt(key, value, expiresAtMs, keepTtl, condition))
        {
            return Reply.NullBulkString.WithoutPropagation();
        }

        Command propagated = expiresAtMs is { } absoluteMs
            ? new Command("SET", key, value, "PXAT", Arguments.Format(absoluteMs))
            : keepTtl ? new Command("SET", key, value, "KEEPTTL") : new Command("SET", key, value);

        return Reply.Ok.WithPropagation(propagated);
    }

    /// <summary><c>SET ... GET</c>: replies with the previous value (or nil) instead of OK.</summary>
    private Reply ExecuteWithGet(string key, string value, long? expiresAtMs, bool keepTtl, SetCondition condition, long nowMs)
    {
        string? previous = keyspace.SetStringAndGetPrevious(key, value, expiresAtMs, keepTtl, condition, out bool written);
        Reply reply = Reply.BulkString(previous);
        if (!written)
        {
            return reply.WithoutPropagation();
        }

        Command propagated = expiresAtMs is { } absoluteMs
            ? absoluteMs <= nowMs
                ? new Command("DEL", key)
                : new Command("SET", key, value, "PXAT", Arguments.Format(absoluteMs))
            : keepTtl ? new Command("SET", key, value, "KEEPTTL") : new Command("SET", key, value);

        return reply.WithPropagation(propagated);
    }
}
