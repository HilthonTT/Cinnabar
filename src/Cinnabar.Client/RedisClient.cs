using System.Globalization;
using System.Runtime.CompilerServices;
using Cinnabar.Client.Internal;
using Cinnabar.Client.PubSub;
using Cinnabar.Protocol;

namespace Cinnabar.Client;

/// <summary>
/// An async client for Cinnabar and other Redis-compatible servers, backed by a connection
/// pool. Thread-safe: create one and share it (register it as a singleton).
/// </summary>
/// <example>
/// <code>
/// await using var client = new RedisClient("localhost", 6379);
/// await client.SetAsync("greeting", "hello", TimeSpan.FromMinutes(5));
/// string? greeting = await client.GetAsync("greeting");
/// </code>
/// </example>
/// <remarks>
/// Server error replies throw <see cref="RedisException"/>; network and protocol failures
/// throw <see cref="RedisConnectionException"/>.
/// </remarks>
public sealed partial class RedisClient : IAsyncDisposable
{
    private readonly ConnectionPool _pool;
    private readonly RedisClientOptions _options;
    private bool _disposed;

    /// <summary>Creates a client from options.</summary>
    public RedisClient(RedisClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
        _pool = new ConnectionPool(options);
    }

    /// <summary>Creates a client for <paramref name="host"/>:<paramref name="port"/> with default options.</summary>
    public RedisClient(string host = "localhost", int port = 6379)
        : this(new RedisClientOptions { Host = host, Port = port })
    {
    }

    /// <summary>The options this client uses.</summary>
    public RedisClientOptions Options => _options;

    /// <summary><c>PING</c>: <see langword="true"/> if the server answers PONG.</summary>
    public async Task<bool> PingAsync(CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["PING"], cancellationToken).ConfigureAwait(false)).AsString() == "PONG";

    /// <summary><c>ECHO message</c></summary>
    public async Task<string?> EchoAsync(string message, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["ECHO", message], cancellationToken).ConfigureAwait(false)).AsString();

    /// <summary><c>CONFIG GET parameter</c>: matching name/value pairs, flattened.</summary>
    public async Task<List<string?>> ConfigGetAsync(string parameter, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["CONFIG", "GET", parameter], cancellationToken).ConfigureAwait(false)).AsStringList();

    /// <summary><c>INFO [section]</c>: the raw INFO text.</summary>
    public async Task<string?> InfoAsync(string? section = null, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(section is null ? ["INFO"] : ["INFO", section], cancellationToken).ConfigureAwait(false)).AsString();

    /// <summary><c>DBSIZE</c>: number of keys.</summary>
    public async Task<long> DbSizeAsync(CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["DBSIZE"], cancellationToken).ConfigureAwait(false)).AsLong();

    /// <summary><c>FLUSHDB</c>: deletes every key.</summary>
    public Task FlushDbAsync(CancellationToken cancellationToken = default) =>
        ExecuteAsync(["FLUSHDB"], cancellationToken);

    /// <summary><c>DEL key [key ...]</c>: number of keys removed.</summary>
    public async Task<long> DeleteAsync(params string[] keys) =>
        (await ExecuteAsync(["DEL", .. keys]).ConfigureAwait(false)).AsLong();

    /// <summary><c>EXISTS key [key ...]</c>: how many of the keys exist.</summary>
    public async Task<long> ExistsAsync(params string[] keys) =>
        (await ExecuteAsync(["EXISTS", .. keys]).ConfigureAwait(false)).AsLong();

    /// <summary><c>PEXPIRE key ms</c>: <see langword="true"/> if the key exists and the TTL was set.</summary>
    public async Task<bool> ExpireAsync(string key, TimeSpan ttl, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["PEXPIRE", key, Format(PositiveMilliseconds(ttl))], cancellationToken).ConfigureAwait(false)).AsLong() == 1;

    /// <summary><c>UNLINK key [key ...]</c>: like DEL; the number of keys removed.</summary>
    public async Task<long> UnlinkAsync(params string[] keys) =>
        (await ExecuteAsync(["UNLINK", .. keys], CancellationToken.None).ConfigureAwait(false)).AsLong();

    /// <summary><c>RENAME key newkey</c>: renames a key, overwriting <paramref name="newKey"/>; keeps the TTL.</summary>
    /// <exception cref="RedisException"><paramref name="key"/> does not exist.</exception>
    public Task RenameAsync(string key, string newKey, CancellationToken cancellationToken = default) =>
        ExecuteAsync(["RENAME", key, newKey], cancellationToken);

    /// <summary><c>RENAMENX key newkey</c>: renames only if <paramref name="newKey"/> does not exist; <see langword="true"/> if renamed.</summary>
    /// <exception cref="RedisException"><paramref name="key"/> does not exist.</exception>
    public async Task<bool> RenameIfNotExistsAsync(string key, string newKey, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["RENAMENX", key, newKey], cancellationToken).ConfigureAwait(false)).AsLong() == 1;

    /// <summary><c>PERSIST key</c>: <see langword="true"/> if a TTL was removed.</summary>
    public async Task<bool> PersistAsync(string key, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["PERSIST", key], cancellationToken).ConfigureAwait(false)).AsLong() == 1;

    /// <summary>
    /// <c>PTTL key</c>: remaining time to live, or <see langword="null"/> if the key does not
    /// exist or has no TTL.
    /// </summary>
    public async Task<TimeSpan?> TimeToLiveAsync(string key, CancellationToken cancellationToken = default)
    {
        long ms = (await ExecuteAsync(["PTTL", key], cancellationToken).ConfigureAwait(false)).AsLong();
        return ms < 0 ? null : TimeSpan.FromMilliseconds(ms);
    }

    /// <summary>
    /// <c>TYPE key</c>: <c>string</c>, <c>list</c>, <c>stream</c>, <c>hash</c>, <c>set</c>,
    /// <c>zset</c> or <c>none</c>.
    /// </summary>
    public async Task<string> TypeAsync(string key, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["TYPE", key], cancellationToken).ConfigureAwait(false)).AsString() ?? "none";

    /// <summary><c>KEYS pattern</c>: keys matching a glob such as <c>user:*</c>.</summary>
    public async Task<List<string?>> KeysAsync(string pattern = "*", CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["KEYS", pattern], cancellationToken).ConfigureAwait(false)).AsStringList();

    /// <summary>
    /// Iterates keys with <c>SCAN</c>, a page at a time, without blocking the server the way
    /// <c>KEYS</c> does. Keys that exist for the whole iteration are returned exactly once.
    /// </summary>
    /// <param name="pattern">Only keys matching this glob (<c>MATCH</c>).</param>
    /// <param name="type">Only keys of this type, such as <c>hash</c> (<c>TYPE</c>).</param>
    /// <param name="pageSize">How many keys the server examines per call (<c>COUNT</c>).</param>
    /// <param name="cancellationToken">Stops the iteration.</param>
    public async IAsyncEnumerable<string> ScanAsync(
        string? pattern = null,
        string? type = null,
        int pageSize = 100,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        string cursor = "0";
        do
        {
            List<string> command = ["SCAN", cursor, "COUNT", Format(pageSize)];
            if (pattern is not null)
            {
                command.AddRange(["MATCH", pattern]);
            }

            if (type is not null)
            {
                command.AddRange(["TYPE", type]);
            }

            IReadOnlyList<RespValue> page = (await ExecuteAsync([.. command], cancellationToken).ConfigureAwait(false)).AsArray();
            cursor = page[0].AsString() ?? "0";
            foreach (RespValue key in page[1].AsArray())
            {
                yield return key.AsString()!;
            }
        }
        while (cursor != "0");
    }

    /// <summary><c>GET key</c>: the value, or <see langword="null"/> if the key does not exist.</summary>
    public async Task<string?> GetAsync(string key, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["GET", key], cancellationToken).ConfigureAwait(false)).AsString();

    /// <summary><c>SET key value</c></summary>
    public Task SetAsync(string key, string value, CancellationToken cancellationToken = default) =>
        ExecuteAsync(["SET", key, value], cancellationToken);

    /// <summary><c>SET key value PX ms</c>: stores a value that expires after <paramref name="expiry"/>.</summary>
    public Task SetAsync(string key, string value, TimeSpan expiry, CancellationToken cancellationToken = default) =>
        ExecuteAsync(["SET", key, value, "PX", Format(PositiveMilliseconds(expiry))], cancellationToken);

    /// <summary>
    /// <c>SET key value NX [PX ms]</c>: stores the value only if the key does not exist.
    /// Returns <see langword="true"/> if it was stored. Handy for simple locks.
    /// </summary>
    public async Task<bool> SetIfNotExistsAsync(string key, string value, TimeSpan? expiry = null, CancellationToken cancellationToken = default)
    {
        string[] command = expiry is { } ttl
            ? ["SET", key, value, "NX", "PX", Format(PositiveMilliseconds(ttl))]
            : ["SET", key, value, "NX"];
        return !(await ExecuteAsync(command, cancellationToken).ConfigureAwait(false)).IsNull;
    }

    /// <summary><c>MGET key [key ...]</c>: the values, read atomically; <see langword="null"/> for missing keys.</summary>
    public async Task<List<string?>> MGetAsync(params string[] keys) =>
        (await ExecuteAsync(["MGET", .. keys], CancellationToken.None).ConfigureAwait(false)).AsStringList();

    /// <summary><c>MSET key value [key value ...]</c>: sets several strings atomically.</summary>
    public Task MSetAsync(IEnumerable<KeyValuePair<string, string>> values, CancellationToken cancellationToken = default) =>
        ExecuteAsync(["MSET", .. Flatten(values)], cancellationToken);

    /// <summary>
    /// <c>MSETNX key value [key value ...]</c>: sets the strings only if none of the keys exists.
    /// Returns <see langword="true"/> if they were set.
    /// </summary>
    public async Task<bool> MSetIfNotExistsAsync(IEnumerable<KeyValuePair<string, string>> values, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["MSETNX", .. Flatten(values)], cancellationToken).ConfigureAwait(false)).AsLong() == 1;

    /// <summary><c>STRLEN key</c>: the length of the value in bytes.</summary>
    public async Task<long> StrLenAsync(string key, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["STRLEN", key], cancellationToken).ConfigureAwait(false)).AsLong();

    /// <summary><c>INCR key</c>: the new value.</summary>
    public async Task<long> IncrementAsync(string key, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["INCR", key], cancellationToken).ConfigureAwait(false)).AsLong();

    /// <summary><c>DECR key</c>: the new value.</summary>
    public async Task<long> DecrementAsync(string key, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["DECR", key], cancellationToken).ConfigureAwait(false)).AsLong();

    /// <summary><c>INCRBY key delta</c>: the new value.</summary>
    public async Task<long> IncrementByAsync(string key, long delta, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["INCRBY", key, Format(delta)], cancellationToken).ConfigureAwait(false)).AsLong();

    /// <summary><c>DECRBY key delta</c>: the new value.</summary>
    public async Task<long> DecrementByAsync(string key, long delta, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["DECRBY", key, Format(delta)], cancellationToken).ConfigureAwait(false)).AsLong();

    /// <summary><c>INCRBYFLOAT key increment</c>: the new value (a missing key starts at 0).</summary>
    public async Task<double> IncrementByFloatAsync(string key, double delta, CancellationToken cancellationToken = default)
    {
        string text = (await ExecuteAsync(["INCRBYFLOAT", key, delta.ToString("R", CultureInfo.InvariantCulture)], cancellationToken)
            .ConfigureAwait(false)).AsString()!;
        return double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    /// <summary><c>LPUSH key value [value ...]</c>: the new length.</summary>
    public async Task<long> LPushAsync(string key, params string[] values) =>
        (await ExecuteAsync(["LPUSH", key, .. values]).ConfigureAwait(false)).AsLong();

    /// <summary><c>RPUSH key value [value ...]</c>: the new length.</summary>
    public async Task<long> RPushAsync(string key, params string[] values) =>
        (await ExecuteAsync(["RPUSH", key, .. values]).ConfigureAwait(false)).AsLong();

    /// <summary><c>LPOP key</c>: the first element, or <see langword="null"/>.</summary>
    public async Task<string?> LPopAsync(string key, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["LPOP", key], cancellationToken).ConfigureAwait(false)).AsString();

    /// <summary><c>LPOP key count</c>: up to <paramref name="count"/> elements (empty if the key does not exist).</summary>
    public async Task<List<string?>> LPopAsync(string key, int count, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["LPOP", key, Format(count)], cancellationToken).ConfigureAwait(false)).AsStringList();

    /// <summary><c>RPOP key</c>: the last element, or <see langword="null"/>.</summary>
    public async Task<string?> RPopAsync(string key, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["RPOP", key], cancellationToken).ConfigureAwait(false)).AsString();

    /// <summary>
    /// <c>BLPOP key [key ...] timeout</c>: waits up to <paramref name="timeout"/> (forever if
    /// <see langword="null"/>) for an element. Returns the key it came from and the element,
    /// or <see langword="null"/> on timeout.
    /// </summary>
    /// <remarks>Holds a pooled connection while waiting.</remarks>
    public async Task<(string Key, string Value)?> BLPopAsync(
        IReadOnlyCollection<string> keys,
        TimeSpan? timeout,
        CancellationToken cancellationToken = default)
    {
        string seconds = BlockSeconds(timeout);
        RespValue reply = await ExecuteAsync(["BLPOP", .. keys, seconds], cancellationToken).ConfigureAwait(false);

        return reply.IsNull || reply.AsArray() is not [var key, var value]
            ? null
            : (key.AsString()!, value.AsString()!);
    }

    /// <summary><c>BLPOP key timeout</c> with the timeout in seconds; 0 waits forever.</summary>
    public Task<(string Key, string Value)?> BLPopAsync(string key, double timeoutSeconds = 0, CancellationToken cancellationToken = default) =>
        BLPopAsync([key], timeoutSeconds > 0 ? TimeSpan.FromSeconds(timeoutSeconds) : null, cancellationToken);

    /// <summary><c>LLEN key</c></summary>
    public async Task<long> LLenAsync(string key, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["LLEN", key], cancellationToken).ConfigureAwait(false)).AsLong();

    /// <summary><c>LRANGE key start end</c>: inclusive; negative indexes count from the end.</summary>
    public async Task<List<string?>> LRangeAsync(string key, long start = 0, long end = -1, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["LRANGE", key, Format(start), Format(end)], cancellationToken).ConfigureAwait(false)).AsStringList();

    /// <summary><c>LPUSHX key value [value ...]</c>: pushes only if the list exists; the new length, or 0.</summary>
    public async Task<long> LPushIfExistsAsync(string key, params string[] values) =>
        (await ExecuteAsync(["LPUSHX", key, .. values]).ConfigureAwait(false)).AsLong();

    /// <summary><c>RPUSHX key value [value ...]</c>: pushes only if the list exists; the new length, or 0.</summary>
    public async Task<long> RPushIfExistsAsync(string key, params string[] values) =>
        (await ExecuteAsync(["RPUSHX", key, .. values]).ConfigureAwait(false)).AsLong();

    /// <summary><c>LINDEX key index</c>: the element at an index (negative counts from the end), or <see langword="null"/>.</summary>
    public async Task<string?> LIndexAsync(string key, long index, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["LINDEX", key, Format(index)], cancellationToken).ConfigureAwait(false)).AsString();

    /// <summary><c>LSET key index value</c>: replaces the element at an index.</summary>
    /// <exception cref="RedisException">The key does not exist or the index is out of range.</exception>
    public Task LSetAsync(string key, long index, string value, CancellationToken cancellationToken = default) =>
        ExecuteAsync(["LSET", key, Format(index), value], cancellationToken);

    /// <summary>
    /// <c>LINSERT key BEFORE|AFTER pivot value</c>: the new length, -1 if the pivot was not
    /// found, or 0 if the key does not exist.
    /// </summary>
    public async Task<long> LInsertAsync(string key, bool before, string pivot, string value, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["LINSERT", key, before ? "BEFORE" : "AFTER", pivot, value], cancellationToken).ConfigureAwait(false)).AsLong();

    /// <summary>
    /// <c>LREM key count value</c>: removes the first <paramref name="count"/> matches from the
    /// head (positive), from the tail (negative), or all of them (0); the number removed.
    /// </summary>
    public async Task<long> LRemAsync(string key, long count, string value, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["LREM", key, Format(count), value], cancellationToken).ConfigureAwait(false)).AsLong();

    /// <summary><c>LTRIM key start stop</c>: keeps only the inclusive range; negative indexes count from the end.</summary>
    public Task LTrimAsync(string key, long start, long stop, CancellationToken cancellationToken = default) =>
        ExecuteAsync(["LTRIM", key, Format(start), Format(stop)], cancellationToken);

    /// <summary><c>LPOS key element [RANK rank]</c>: the index of a matching element, or <see langword="null"/>.</summary>
    /// <param name="key">The list key.</param>
    /// <param name="element">The value to look for.</param>
    /// <param name="rank">1 for the first match from the head, 2 for the second, -1 for the first from the tail...</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public async Task<long?> LPosAsync(string key, string element, long rank = 1, CancellationToken cancellationToken = default)
    {
        RespValue reply = await ExecuteAsync(["LPOS", key, element, "RANK", Format(rank)], cancellationToken).ConfigureAwait(false);
        return reply.IsNull ? null : reply.AsLong();
    }

    /// <summary>
    /// <c>LMOVE source destination LEFT|RIGHT LEFT|RIGHT</c>: atomically pops from one end of
    /// <paramref name="source"/> and pushes onto one end of <paramref name="destination"/>.
    /// Returns the element, or <see langword="null"/> if the source is empty.
    /// </summary>
    /// <param name="source">The list to pop from.</param>
    /// <param name="destination">The list to push onto (may be the same list).</param>
    /// <param name="fromLeft">Pop from the head (<c>LEFT</c>) rather than the tail.</param>
    /// <param name="toLeft">Push onto the head (<c>LEFT</c>) rather than the tail.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public async Task<string?> LMoveAsync(string source, string destination, bool fromLeft, bool toLeft, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["LMOVE", source, destination, Side(fromLeft), Side(toLeft)], cancellationToken).ConfigureAwait(false)).AsString();

    /// <summary>
    /// <c>BLMOVE source destination LEFT|RIGHT LEFT|RIGHT timeout</c>: like
    /// <see cref="LMoveAsync"/>, but waits up to <paramref name="timeout"/> (forever if
    /// <see langword="null"/>) for the source to receive an element. <see langword="null"/> on timeout.
    /// </summary>
    /// <remarks>Holds a pooled connection while waiting.</remarks>
    public async Task<string?> BLMoveAsync(
        string source,
        string destination,
        bool fromLeft,
        bool toLeft,
        TimeSpan? timeout,
        CancellationToken cancellationToken = default)
    {
        string seconds = BlockSeconds(timeout);
        return (await ExecuteAsync(["BLMOVE", source, destination, Side(fromLeft), Side(toLeft), seconds], cancellationToken)
            .ConfigureAwait(false)).AsString();
    }

    private static string Side(bool left) => left ? "LEFT" : "RIGHT";

    /// <summary>
    /// <c>XADD key id field value [...]</c>: appends an entry and returns its ID.
    /// Use <c>*</c> as <paramref name="id"/> to let the server generate it.
    /// </summary>
    public async Task<string> XAddAsync(
        string key,
        string id,
        IEnumerable<KeyValuePair<string, string>> fields,
        CancellationToken cancellationToken = default)
    {
        List<string> command = ["XADD", key, id];
        foreach ((string field, string value) in fields)
        {
            command.Add(field);
            command.Add(value);
        }

        if (command.Count == 3)
        {
            throw new ArgumentException("A stream entry needs at least one field.", nameof(fields));
        }

        return (await ExecuteAsync([.. command], cancellationToken).ConfigureAwait(false)).AsString()!;
    }

    /// <summary><c>XADD key * field value [...]</c>: appends with a server-generated ID.</summary>
    public Task<string> XAddAsync(string key, IEnumerable<KeyValuePair<string, string>> fields, CancellationToken cancellationToken = default) =>
        XAddAsync(key, "*", fields, cancellationToken);

    /// <summary><c>XLEN key</c></summary>
    public async Task<long> XLenAsync(string key, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["XLEN", key], cancellationToken).ConfigureAwait(false)).AsLong();

    /// <summary><c>XRANGE key start end [COUNT n]</c>: entries between two IDs, inclusive (<c>-</c>/<c>+</c> for min/max).</summary>
    public async Task<List<RedisStreamEntry>> XRangeAsync(
        string key,
        string start = "-",
        string end = "+",
        int? count = null,
        CancellationToken cancellationToken = default)
    {
        string[] command = count is { } n ? ["XRANGE", key, start, end, "COUNT", Format(n)] : ["XRANGE", key, start, end];
        return ParseEntries(await ExecuteAsync(command, cancellationToken).ConfigureAwait(false));
    }

    /// <summary><c>PUBLISH channel message</c>: number of subscribers that received it.</summary>
    public async Task<long> PublishAsync(string channel, string message, CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(["PUBLISH", channel, message], cancellationToken).ConfigureAwait(false)).AsLong();

    /// <summary>
    /// Subscribes on a new dedicated connection. Returns once the server has confirmed every
    /// channel. Dispose the subscriber to unsubscribe and close the connection.
    /// </summary>
    public async Task<RedisSubscriber> SubscribeAsync(IReadOnlyCollection<string> channels, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (channels.Count == 0)
        {
            throw new ArgumentException("Subscribe to at least one channel.", nameof(channels));
        }

        RedisConnection connection = await RedisConnection.OpenAsync(_options, cancellationToken).ConfigureAwait(false);
        return await RedisSubscriber.StartAsync(connection, channels, [], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Subscribes to <paramref name="channels"/>; see <see cref="SubscribeAsync(IReadOnlyCollection{string}, CancellationToken)"/>.</summary>
    public Task<RedisSubscriber> SubscribeAsync(params string[] channels) => SubscribeAsync(channels, CancellationToken.None);

    /// <summary>
    /// Subscribes to every channel matching the glob <paramref name="patterns"/>
    /// (<c>PSUBSCRIBE</c>) on a new dedicated connection. Messages carry the
    /// <see cref="RedisMessage.Pattern"/> they matched. Dispose the subscriber to unsubscribe.
    /// </summary>
    public async Task<RedisSubscriber> PSubscribeAsync(IReadOnlyCollection<string> patterns, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (patterns.Count == 0)
        {
            throw new ArgumentException("Subscribe to at least one pattern.", nameof(patterns));
        }

        RedisConnection connection = await RedisConnection.OpenAsync(_options, cancellationToken).ConfigureAwait(false);
        return await RedisSubscriber.StartAsync(connection, [], patterns, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Subscribes to <paramref name="patterns"/>; see <see cref="PSubscribeAsync(IReadOnlyCollection{string}, CancellationToken)"/>.</summary>
    public Task<RedisSubscriber> PSubscribeAsync(params string[] patterns) => PSubscribeAsync(patterns, CancellationToken.None);

    /// <summary>
    /// Runs commands as a transaction (<c>MULTI</c> … <c>EXEC</c>) on one connection and
    /// returns each command's reply. Replies may be errors (inspect them or call
    /// <see cref="RespValueExtensions.ThrowIfError"/>).
    /// </summary>
    /// <example>
    /// <code>
    /// IReadOnlyList&lt;RespValue&gt; results = await client.ExecuteTransactionAsync(
    /// [
    ///     ["INCR", "visits"],
    ///     ["EXPIRE", "visits", "60"],
    /// ]);
    /// </code>
    /// </example>
    /// <exception cref="RedisException">The server rejected the transaction (for example EXECABORT).</exception>
    public async Task<IReadOnlyList<RespValue>> ExecuteTransactionAsync(
        IReadOnlyList<string[]> commands,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        List<IReadOnlyList<string>> batch = [["MULTI"], .. commands, ["EXEC"]];
        await using ConnectionPool.Lease lease = await _pool.RentAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<RespValue> replies = await lease.Connection.ExecuteManyAsync(batch, cancellationToken).ConfigureAwait(false);

        RespValue exec = replies[^1].ThrowIfError();
        if (exec.IsNull)
        {
            throw new RedisException("EXECABORT Transaction aborted.");
        }

        return exec.AsArray();
    }

    /// <summary>
    /// Runs an optimistic transaction: <c>WATCH</c>es <paramref name="watch"/>, lets
    /// <paramref name="prepare"/> read current values and decide what to write, then runs
    /// those commands in <c>MULTI</c> … <c>EXEC</c>, all on one connection.
    /// </summary>
    /// <param name="watch">Keys whose modification by anyone should cancel the transaction.</param>
    /// <param name="prepare">
    /// Receives a function that runs a command on the transaction's connection (use it for
    /// reads), and returns the commands to queue.
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// Each queued command's reply, or <see langword="null"/> if a watched key changed before
    /// EXEC and nothing was written; retry in that case.
    /// </returns>
    /// <example>
    /// <code>
    /// IReadOnlyList&lt;RespValue&gt;? result;
    /// do
    /// {
    ///     result = await client.ExecuteTransactionAsync(["balance"], async read =>
    ///     {
    ///         long balance = long.Parse((await read(["GET", "balance"])).AsString() ?? "0");
    ///         return [["SET", "balance", (balance - 10).ToString()]];
    ///     });
    /// }
    /// while (result is null);
    /// </code>
    /// </example>
    /// <exception cref="RedisException">The server rejected the transaction (for example EXECABORT).</exception>
    public async Task<IReadOnlyList<RespValue>?> ExecuteTransactionAsync(
        IReadOnlyCollection<string> watch,
        Func<Func<string[], Task<RespValue>>, Task<IReadOnlyList<string[]>>> prepare,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(prepare);
        if (watch.Count == 0)
        {
            throw new ArgumentException("Watch at least one key.", nameof(watch));
        }

        await using ConnectionPool.Lease lease = await _pool.RentAsync(cancellationToken).ConfigureAwait(false);
        RedisConnection connection = lease.Connection;
        (await connection.ExecuteAsync(["WATCH", .. watch], cancellationToken).ConfigureAwait(false)).ThrowIfError();

        IReadOnlyList<string[]> commands;
        try
        {
            commands = await prepare(async command =>
                (await connection.ExecuteAsync(command, cancellationToken).ConfigureAwait(false)).ThrowIfError()).ConfigureAwait(false);
        }
        catch
        {
            // Don't hand a connection with live watches back to the pool.
            if (connection.IsHealthy)
            {
                try
                {
                    await connection.ExecuteAsync(["UNWATCH"], CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Keep the caller's original exception; a failed UNWATCH leaves the
                    // connection faulted, so the pool discards it anyway.
                }
            }

            throw;
        }

        List<IReadOnlyList<string>> batch = [["MULTI"], .. commands, ["EXEC"]];
        IReadOnlyList<RespValue> replies = await connection.ExecuteManyAsync(batch, cancellationToken).ConfigureAwait(false);

        RespValue exec = replies[^1].ThrowIfError();
        return exec.IsNull ? null : exec.AsArray();
    }

    /// <summary>
    /// Runs any command and returns the raw reply. Error replies throw <see cref="RedisException"/>.
    /// </summary>
    public Task<RespValue> ExecuteAsync(params string[] command) => ExecuteAsync(command, CancellationToken.None);

    /// <summary>
    /// Runs any command and returns the raw reply. Error replies throw <see cref="RedisException"/>.
    /// </summary>
    public async Task<RespValue> ExecuteAsync(string[] command, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfZero(command.Length);

        await using ConnectionPool.Lease lease = await _pool.RentAsync(cancellationToken).ConfigureAwait(false);
        RespValue reply = await lease.Connection.ExecuteAsync(command, cancellationToken).ConfigureAwait(false);
        return reply.ThrowIfError();
    }

    /// <summary>Closes every pooled connection.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _pool.DisposeAsync().ConfigureAwait(false);
    }

    private static string Format(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Whole milliseconds for a positive duration, rounded up to at least 1: truncating a
    /// sub-millisecond value to 0 would mean "forever" for blocking commands and "delete now"
    /// for PEXPIRE.
    /// </summary>
    private static long PositiveMilliseconds(TimeSpan value) =>
        value > TimeSpan.Zero ? Math.Max(1, (long)Math.Ceiling(value.TotalMilliseconds)) : (long)value.TotalMilliseconds;

    /// <summary>A blocking-command timeout in seconds; <see langword="null"/> waits forever (0).</summary>
    private static string BlockSeconds(TimeSpan? timeout) =>
        timeout is { } t
            ? (PositiveMilliseconds(t) / 1000.0).ToString("0.###", CultureInfo.InvariantCulture)
            : "0";

    private static IEnumerable<string> Flatten(IEnumerable<KeyValuePair<string, string>> pairs) =>
        pairs.SelectMany(pair => new[] { pair.Key, pair.Value });

    private static List<RedisStreamEntry> ParseEntries(RespValue reply)
    {
        var entries = new List<RedisStreamEntry>();
        foreach (RespValue entry in reply.AsArray())
        {
            // Redis 6.2 XAUTOCLAIM/XCLAIM return nil for pending entries that were deleted.
            if (entry.IsNull || entry.AsArray() is not [var id, var fieldList])
            {
                continue;
            }

            // A pending entry that was deleted comes back with a null field list.
            IReadOnlyList<RespValue> flat = fieldList.IsNull ? [] : fieldList.AsArray();
            var fields = new List<KeyValuePair<string, string>>(flat.Count / 2);
            for (int i = 0; i + 1 < flat.Count; i += 2)
            {
                fields.Add(new KeyValuePair<string, string>(flat[i].AsString() ?? "", flat[i + 1].AsString() ?? ""));
            }

            entries.Add(new RedisStreamEntry(id.AsString() ?? "", fields));
        }

        return entries;
    }
}
