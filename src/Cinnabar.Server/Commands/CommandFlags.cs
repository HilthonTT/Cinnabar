namespace Cinnabar.Server.Commands;

/// <summary>Behaviour flags the dispatcher uses to route and validate a command.</summary>
[Flags]
internal enum CommandFlags
{
    /// <summary>A read-only command with no special handling.</summary>
    None = 0,

    /// <summary>
    /// Changes data. Rejected on replicas and propagated from masters to replicas.
    /// </summary>
    Write = 1 << 0,

    /// <summary>
    /// May wait (BLPOP, XREAD BLOCK, WAIT). Blocking writes propagate their own effect,
    /// because the dispatcher must not hold the replication barrier while they wait.
    /// </summary>
    Blocking = 1 << 1,

    /// <summary>Allowed while the connection is in subscribed (pub/sub) mode.</summary>
    PubSub = 1 << 2,

    /// <summary>Allowed before AUTH.</summary>
    NoAuth = 1 << 3,

    /// <summary>
    /// Runs immediately inside MULTI instead of being queued (MULTI, EXEC, DISCARD, WATCH).
    /// Also runs without the transaction gate: these manage transactions rather than data.
    /// </summary>
    Transaction = 1 << 4,

    /// <summary>
    /// Runs without holding the transaction gate, because it can take a long time and does not
    /// need to be isolated from EXEC (PSYNC streams a whole snapshot to a replica).
    /// </summary>
    NoGate = 1 << 5,

    /// <summary>
    /// A write that only removes data (DEL, LPOP, LTRIM, ...), so it is still allowed when the
    /// server is over <c>maxmemory</c> and cannot evict anything; every other write is then
    /// refused with <c>OOM</c>.
    /// </summary>
    FreesMemory = 1 << 6,

    /// <summary>
    /// Refused inside MULTI. PSYNC streams a snapshot to the socket, and doing that while EXEC
    /// holds the transaction gate exclusively would stall every client until the peer reads.
    /// </summary>
    NoMulti = 1 << 7,
}
