# Changelog

## Unreleased

### Added

- **Lists**: `LINDEX`, `LSET`, `LINSERT`, `LREM`, `LTRIM`, `LPOS` (with `RANK`, `COUNT`,
  `MAXLEN`), `LPUSHX`, `RPUSHX`, `LMOVE`, `RPOPLPUSH`, and the blocking `BLMOVE` and
  `BRPOPLPUSH`. Moves are replicated as `LMOVE` and wake clients blocked on the destination.
- **Keys and strings**: `RENAME`, `RENAMENX`, `UNLINK`, and `INCRBYFLOAT` (replicated as
  `SET ... KEEPTTL` with the result).
- **Pattern subscriptions**: `PSUBSCRIBE`, `PUNSUBSCRIBE` (`pmessage` pushes), and
  `PUBSUB CHANNELS`/`NUMSUB`/`NUMPAT`. `INFO` reports `pubsub_patterns`.
- **Memory limit and eviction**: `--maxmemory`, `--maxmemory-policy` (`noeviction`,
  `allkeys-lru`, `volatile-lru`, `allkeys-random`, `volatile-random`, `volatile-ttl`) and
  `--maxmemory-samples` (also `Memory` in the JSON file). Writes over the limit evict sampled
  keys, replicated as `DEL`, or fail with `OOM`. `INFO` gains `Memory` (`used_memory`,
  `maxmemory`, `maxmemory_policy`) and `Stats` (`evicted_keys`) sections; `CONFIG GET` reports
  the settings; new metrics `cinnabar_memory_used_bytes` and `cinnabar_evicted_keys_total`.
- **Streams are persisted.** RDB snapshots now include streams with their consumer groups
  (pending entries, consumers, last delivered IDs), so streams survive restarts and reach
  replicas on full sync.
- Client: typed consumer-group methods (`XGroupCreateAsync`, `XReadGroupAsync`, `XAckAsync`,
  `XPendingAsync`, `XClaimAsync`, `XAutoClaimAsync`, ...), `XReadAsync`, `PSubscribeAsync`
  (with `RedisMessage.Pattern`), and methods for the new list, key and string commands.

- **Hashes**: `HSET`, `HMSET`, `HSETNX`, `HGET`, `HMGET`, `HGETALL`, `HKEYS`, `HVALS`, `HDEL`,
  `HEXISTS`, `HLEN`, `HSTRLEN`, `HINCRBY`, `HINCRBYFLOAT`, `HSCAN`.
- **Sets**: `SADD`, `SREM`, `SISMEMBER`, `SMISMEMBER`, `SMEMBERS`, `SCARD`, `SPOP`,
  `SRANDMEMBER`, `SMOVE`, `SINTER`, `SUNION`, `SDIFF`, `SINTERSTORE`, `SUNIONSTORE`,
  `SDIFFSTORE`, `SINTERCARD`, `SSCAN`.
- **Sorted sets**: `ZADD` (with `NX`, `XX`, `GT`, `LT`, `CH`, `INCR`), `ZINCRBY`, `ZREM`,
  `ZSCORE`, `ZMSCORE`, `ZCARD`, `ZCOUNT`, `ZLEXCOUNT`, `ZRANK`/`ZREVRANK` (with `WITHSCORE`),
  `ZRANGE` (by rank, `BYSCORE` or `BYLEX`, with `REV`, `LIMIT`, `WITHSCORES`), `ZREVRANGE`,
  `ZRANGEBYSCORE`, `ZREVRANGEBYSCORE`, `ZRANGEBYLEX`, `ZREVRANGEBYLEX`, `ZPOPMIN`, `ZPOPMAX`,
  `ZREMRANGEBYRANK`, `ZREMRANGEBYSCORE`, `ZREMRANGEBYLEX`, `ZSCAN`.
- **Stream consumer groups**: `XGROUP` (`CREATE` with `MKSTREAM`, `SETID`, `DESTROY`,
  `CREATECONSUMER`, `DELCONSUMER`), `XREADGROUP` (with `BLOCK` and `NOACK`), `XACK`,
  `XPENDING`, `XCLAIM`, `XAUTOCLAIM`.
- **`WATCH`/`UNWATCH`** for optimistic transactions. A watched key that is written, deleted,
  expires or is flushed before `EXEC` makes `EXEC` return a null array.
- **`SCAN`** with `MATCH`, `COUNT` and `TYPE`, guaranteeing that a key present for the whole
  iteration is returned exactly once.
- `MGET`, `MSET`, `MSETNX`, `STRLEN`.
- RDB snapshots now include hashes, sets and sorted sets (RDB types 2, 4 and 5), and the
  reader loads them, plus text-score sorted sets (type 3).
- Client: typed methods for hashes, sets and sorted sets (`RedisSortedSetEntry`), `MGetAsync`,
  `MSetAsync`, `MSetIfNotExistsAsync`, `StrLenAsync`, `ScanAsync` (an `IAsyncEnumerable`), and
  an `ExecuteTransactionAsync` overload that watches keys and returns `null` when the
  transaction was aborted.

### Changed

- **.NET 11.** All projects target `net11.0`; Docker images use the 11.0 runtime and SDK, CI
  uses the 11.0 SDK, and `Microsoft.Extensions.*` packages are on 11.0. The sample drops its
  `Microsoft.OpenApi` 2.x pin, because `Microsoft.AspNetCore.OpenApi` 11 brings in the fixed 3.x line.
- **Binary safety.** The server now keeps keys and values as byte strings (one `char` per
  byte, decoded as Latin-1) instead of decoding them as UTF-8. Any payload, including invalid
  UTF-8, round-trips exactly; `STRLEN` and `HSTRLEN` count bytes; members sort byte by byte.
  Clients that send UTF-8 text see no difference.
- **Transactions are isolated.** `EXEC` runs while no other client's command is running
  (a shared/exclusive `TransactionGate`), so its commands can no longer interleave with
  other clients' commands. Blocking commands release the gate while they wait, so a blocked
  `BLPOP` never stalls an `EXEC`.
- Multi-key operations (`MSET`, `SMOVE`, `SINTERSTORE`, ...) lock all their keys at once, in
  a fixed order, and are atomic.
- Background, periodic and shutdown snapshots never contain half of a transaction, and an
  older copy can no longer overwrite a newer file.
- `TYPE` reports `hash`, `set` and `zset`.
- Replication rewrites more commands so replicas stay identical: `SPOP` → `SREM` of the
  removed members, `HINCRBYFLOAT` → `HSET` with the result, and consumer-group deliveries →
  `XCLAIM ... TIME ... FORCE LASTID`.

### Security

- **Unauthenticated clients get tight input limits.** When `requirepass` is set, a client that
  has not yet authenticated may send at most 10 arguments, 16 KB per argument and no nested
  arrays, as in Redis. Anything larger is a protocol error and closes the connection. Before this
  change, an unauthenticated peer could make the server buffer a 512 MB bulk string or a
  1M-element array.
- **Output buffer limits.** A pub/sub subscriber with more than 32 MB of unsent messages is
  disconnected. A replica more than 256 MB behind is also disconnected; it reconnects and
  resynchronises. Before this change, a peer that subscribed (or sent `PSYNC`) and then stopped
  reading made the server keep everything in memory.
- **MULTI queue limit.** A transaction may queue at most 100,000 commands and 512 MB of
  arguments; past that the command is refused and `EXEC` aborts.
- **PSYNC** is refused inside `MULTI`. Run by `EXEC`, it sent the whole snapshot while holding the
  transaction gate, so a client that did not read stalled every other client. At most 4 full syncs
  build snapshots at once.
- **Replica connections are rate-limited.** Only their `REPLCONF` commands are exempt; before,
  sending `PSYNC` exempted every later command on that connection.
- **`REPLCONF ACK`** offsets are capped at the master's offset, so a fake replica cannot make
  `WAIT` count writes it never received.
- **Replicas apply only plain write commands** from the replication stream and ignore anything
  else (`SUBSCRIBE`, blocking commands, admin commands). The RDB transfer header is length-limited.
- **RDB loading** (startup files and full syncs) checks the LZF uncompressed length against the
  maximum possible expansion before allocating. Before, about 10 bytes could demand a 2 GB buffer.
  Oversized lengths and number-parsing failures are now reported as `InvalidDataException`
  (corrupt file) instead of escaping as other exception types.
- **`CONFIG GET` no longer reveals `requirepass` or `masterauth`**; a set password reads as
  `<redacted>`.
- **`SRANDMEMBER` with a negative count** is limited to 10,000,000 (compare CVE-2023-25155).
  `LREM` with count `-9223372036854775808` no longer overflows. `XCLAIM` clamps `IDLE`/`TIME`
  values that would put the delivery time before the epoch or in the future to now, as Redis does.
- Blocking writes (`XREADGROUP`) now respect `maxmemory`.
- Unexpected errors reply `ERR internal error ...`; the details go only to the server log.
- The Prometheus endpoint listens on the `--bind` address instead of on every interface. The
  server logs a warning at startup when it listens beyond loopback without a password.
- Snapshots are written to a randomly named temporary file opened with `CreateNew`, readable only
  by the server's user on Unix.
- The per-IP connection and rate-limit table drops IPs without connections once it grows past
  10,000 entries.
- `docker-compose.yml` publishes the RESP and metrics ports on `127.0.0.1` only.
- Sample web API: removed the `/redis/config/{parameter}` endpoint (it exposed `CONFIG GET` over
  HTTP), capped `BLPOP` timeouts at 30 s so requests cannot hold every pooled connection, and
  stopped returning connection-error details to HTTP clients.

### Breaking changes

- `Cinnabar.Storage`: a stream's `KeySnapshot.Value` is now a `StreamSnapshot` (entries and
  consumer groups) rather than a list of `StreamEntry`; `Keyspace.Load` still accepts the old
  form. `RdbWriter` writes streams (RDB value type 200) instead of skipping them, so files
  that contain streams no longer load in Redis.
- `Cinnabar.Client`: `RedisMessage` gained an optional third parameter, `Pattern`.

- `Cinnabar.Protocol`: `RespEncoder.SimpleString`, `Error`, `BulkString(string)`,
  `BulkStringArray` and `Encode` take an optional `Encoding`; this is source-compatible but
  needs a recompile. `RespReaderOptions.Server` now decodes byte for byte (Latin-1); use the
  new `TextEncoding` property to choose.
- `Cinnabar.Storage`: `RdbReader` and `RdbWriter` treat strings as byte strings (Latin-1),
  so text must be converted with `ByteString.FromText` before it is stored or written.
  `KeyType` gained `Hash`, `Set` and `SortedSet`. `KeySnapshot.Value` can hold the new types.

## 1.0.0: redis-clone becomes Cinnabar

The project is renamed **Cinnabar** and restructured into class libraries. Most of the code
was rewritten on the way, and a long list of bugs was fixed.

### Renamed

| Before | After |
|---|---|
| `redis-clone.slnx` | `Cinnabar.slnx` |
| `src/RedisClone.CLI` (server) | `src/Cinnabar.Server` |
| `src/RedisClone.Client` | `src/Cinnabar.Client` |
| `src/RedisClone.CLI.Tests` | `tests/Cinnabar.Server.Tests` (plus four new test projects) |
| `src/WebApp.Example` | `samples/Cinnabar.Samples.WebApi` |
| Namespaces `RedisClone.*` | `Cinnabar.*` |
| Metrics prefix `redis_clone_server_` | `cinnabar_` |

### New structure

- **`Cinnabar.Protocol`**: one RESP2 reader/encoder shared by server and client. Previously
  each had its own copy, and the server also had a third, string-splitting parser for replication.
- **`Cinnabar.Storage`**: the keyspace and RDB persistence as a library with no networking dependencies.
- **Server feature folders**: `Commands/<Family>`, `Networking`, `Replication`, `Persistence`,
  `PubSub`, `Blocking`, `Security`, `Configuration`, `Diagnostics`, `Hosting`.
- **One handler shape**: `ValueTask<Reply> ExecuteAsync(...)` with a declarative
  `[Command("NAME", MinArgs, MaxArgs, Flags)]` attribute. This replaces the
  `Handle`/`HandleAsync`/`LongOperation` split, the `CommandType` enum and the three
  validation attributes. Handlers are discovered automatically.
- `Microsoft.Extensions.Logging` replaces `Console.WriteLine` (the server used to print
  several lines for every command).
- Shared build settings live in `Directory.Build.props`.
- Docs: rewritten README plus `docs/` (architecture, commands, configuration, client guide).

### Fixed: server

- **Every command failed with `NOAUTH`** unless the caller remembered to set the auth state
  on the connection. This broke 15 of the existing tests.
- **Replication didn't work.** Writes were never propagated (`PropagateCommand` had no
  callers), and there were no `PSYNC`, `REPLCONF` or `INFO` handlers, so a replica handshake
  could not complete. The replica also split its incoming byte stream on every `*` byte,
  which corrupted any value containing `*` and any command split across TCP reads.
  Replication now works end to end: snapshot transfer, ordered streaming, `WAIT`, reconnects.
- Replicas started from a hard-coded empty RDB, so data written before they connected was
  missing. They now receive a real snapshot, taken consistently with the replication
  offset (see `WriteBarrier`).
- `XADD *` and relative expiries were replayed on replicas, producing different IDs and
  expiry times. They are now replicated as resolved IDs and absolute times.
- `DEL`, `EXPIRE`, `PEXPIRE`, `LPOP`, `RPOP` and `BLPOP` were never replicated.
- Replicas accepted writes from clients. They now return `READONLY`.
- **`XREAD BLOCK` never woke up**: `XADD` published a different event type from the one
  `XREAD` subscribed to, and `$` was never resolved to the last ID.
- **`BLPOP` could miss pushes or hang**: a push between the first check and subscribing was
  lost; with several waiters, every notification went to the first one; an invalid timeout
  threw and killed the connection; the timeout used the current culture (`1,5` vs `1.5`).
- A client that disconnected while blocked in `BLPOP` stayed registered and could swallow
  a later push.
- **Connections were never cleaned up**: `ClientConnection` was never disposed, and pub/sub
  subscriptions were never removed on disconnect, leaking memory and queuing messages forever.
- The rate limiter's refill rate rounded to zero, so after its initial burst a client was
  throttled **forever**.
- **Invalid RESP**: empty arrays were sent as `$*0` (for `XRANGE`, `LRANGE`, `LPOP`/`RPOP` on a
  missing key), and bulk-string arrays used character counts instead of UTF-8 byte counts,
  which corrupted the stream for non-ASCII values.
- A key could hold a string and a list at the same time (`SET` didn't replace lists, and
  `LPUSH` didn't check types). There is now one keyspace and `WRONGTYPE` errors.
- `INCR`/`INCRBY` removed the key's TTL and didn't detect overflow.
- `EXISTS` and `UNSUBSCRIBE` ignored every argument after the first.
- `KEYS` without an argument crashed the connection; only `*` was supported, and expired
  keys were listed.
- `ECHO` replied with a simple string (broken by newlines) instead of a bulk string.
- `SUBSCRIBE` wrapped its confirmations in an extra array.
- Subscribed mode allowed every command not explicitly marked otherwise, instead of only
  `(UN)SUBSCRIBE`/`PING`/`QUIT`.
- Pub/sub messages and replies could interleave mid-frame on the same socket.
- `CONFIG GET` of an unknown parameter returned a null bulk string instead of an empty array.
- `TTL` truncated instead of rounding, and returned `-2` for lists and streams.
- `EXEC` didn't abort after a rejected command (`EXECABORT`).
- `WAIT` could hang past its timeout when a replica was dead.
- A malformed request (or an unexpected exception in any handler) terminated the connection
  with no reply.
- Untrusted length headers were unbounded: `*2147483647` made the server allocate a huge array.
- The settings file was written with `File.OpenWrite`, which doesn't truncate, leaving
  corrupt JSON when the new content was shorter. A stale `--replicaof` saved in that file
  also made a later master try to replicate. Settings are no longer written at all.
- The process-wide `AppSettings.Default` instance was mutated at startup and shared between tests.
- **RDB checksums were incompatible with Redis.** The CRC-64 table was built with the
  reflected (right-shift) algorithm but the unreflected Jones polynomial, so real Redis
  dumps failed verification. Verification also read the stored checksum with host-endian
  `BitConverter`. Checksums now match Redis (tested against the published check value).
- The RDB reader didn't support LZF-compressed strings (common in real Redis dumps),
  misread signed integer encodings, and failed on `0xF8`/`0xF9` opcodes. A corrupt
  snapshot was silently ignored, and the empty dataset was then saved on shutdown.
- The metrics port being in use crashed startup.

### Fixed: client

- A cancelled or failed command returned its connection to the pool with the reply still
  unread, so **the next caller received the previous command's reply**. Interrupted
  connections are now discarded.
- `MultiAsync`/`ExecAsync`/`DiscardAsync` sent each command on a different pooled
  connection, so transactions never worked. They are replaced by `ExecuteTransactionAsync`.
- `BLPopAsync` formatted the timeout with the current culture (`"1,5"` in French/Belgian locales).
- `LPopAsync(key, count)` threw on a missing key.
- `SubscribeAsync` returned before the server had confirmed the subscription, so early
  messages were lost.
- Returning a connection after the pool was disposed threw `ObjectDisposedException`.
- The sample API built Server-Sent Events JSON by string interpolation, which broke on quotes.
- The sample API pulled in `Microsoft.OpenApi` 2.4.1, affected by GHSA-v5pm-xwqc-g5wc; it is
  now pinned to 2.7.6.

### Added

- Commands: `SET` options (`NX`, `XX`, `EX`, `PX`, `EXAT`, `PXAT`, `KEEPTTL`), `EXPIREAT`,
  `PEXPIREAT`, `PERSIST`, `PTTL`, `BRPOP`, multi-key `BLPOP`, `XLEN`, exclusive `XRANGE`
  bounds, `DBSIZE`, `FLUSHDB`, `FLUSHALL`, `SAVE`, `BGSAVE`, `LASTSAVE`, `INFO`, `COMMAND`,
  `QUIT`, `SELECT`, `CLIENT`, `PSYNC`, `REPLCONF`, and `KEYS` glob patterns.
- Inline commands (`PING\r\n` from telnet/netcat).
- Expiry on every key type, with an injectable clock.
- RDB snapshot writing: `SAVE`, `BGSAVE`, periodic and on-shutdown saves, atomic file replacement.
- Graceful shutdown on Ctrl+C and SIGTERM.
- Flags `--bind`, `--requirepass`, `--masterauth`, `--save-interval`, `--metrics-port`,
  `--loglevel`, `--config`, `--help`; `--replicaof host port` as two tokens.
- `AUTH user pass` now checks the username.
- Client: `DeleteAsync`, `ExistsAsync`, `ExpireAsync`, `PersistAsync`, `TimeToLiveAsync`,
  `SetIfNotExistsAsync`, `RPopAsync`, multi-key `BLPopAsync`, `XLenAsync`, `XRangeAsync`,
  `InfoAsync`, `DbSizeAsync`, `FlushDbAsync`, `ExecuteTransactionAsync`.
- Test projects for Protocol, Storage, Client and end-to-end integration (including replication).

### Breaking changes

- All namespaces, project names and assembly names changed (see *Renamed*).
- Client: `RespValue` now lives in `Cinnabar.Protocol`. `RedisException` and
  `RedisConnectionException` moved to `Cinnabar.Client`, and `ProtocolViolationException` is
  gone (protocol errors surface as `RedisConnectionException`). `MultiAsync`, `ExecAsync`,
  `DiscardAsync`, `AuthAsync` and `TTLAsync` were removed: use `ExecuteTransactionAsync`,
  `Options.Password` and `TimeToLiveAsync`. `RedisConnection` and `ConnectionPool` are now
  internal. Reading `RedisClientOptions.ConnectionString` masks the password.
- Server: the settings file under `%LOCALAPPDATA%/RedisClone` is no longer read or written;
  use `--config`. The default snapshot is now `./data/dump.rdb` (was
  `%LOCALAPPDATA%/RedisClone/backup.rdb`). The default per-IP limits are higher (1,000
  connections, 100,000 commands/s) because the old defaults throttled ordinary load tests.
