using System.Collections.Concurrent;
using Cinnabar.Server.Configuration;

namespace Cinnabar.Server.Security;

/// <summary>
/// Per-IP connection limits and command rate limiting.
/// </summary>
/// <remarks>
/// State is kept per IP address, so reconnecting does not reset a client's rate-limit bucket.
/// To keep memory bounded when many distinct addresses connect (easy with IPv6), entries of
/// IPs with no open connection are swept once the table grows past a threshold.
/// </remarks>
internal sealed class IpGuard(ServerSettings settings, TimeProvider? timeProvider = null)
{
    /// <summary>Table size above which idle entries are swept.</summary>
    internal const int SweepThreshold = 10_000;

    private readonly SecuritySettings _security = settings.Security;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, PerIpState> _states = new();

    // Accepting, releasing and sweeping change connection counts together; commands only read.
    private readonly Lock _connectionsLock = new();
    private int _nextSweepAt = SweepThreshold;
    private int _totalConnections;

    /// <summary>Current number of accepted connections.</summary>
    public int TotalConnections => Volatile.Read(ref _totalConnections);

    /// <summary>Number of IP addresses with state; for tests.</summary>
    internal int TrackedAddresses => _states.Count;

    /// <summary>
    /// Reserves a connection slot for <paramref name="ip"/>. Every successful call must be
    /// paired with <see cref="ReleaseConnection"/>.
    /// </summary>
    /// <returns>A reason to reject the connection, or <see langword="null"/> if it is accepted.</returns>
    public string? TryAcceptConnection(string ip)
    {
        lock (_connectionsLock)
        {
            if (_totalConnections >= _security.MaxConnections)
            {
                return "ERR max number of clients reached";
            }

            if (_states.Count >= _nextSweepAt)
            {
                SweepIdle();
            }

            PerIpState state = GetState(ip);
            if (state.ActiveConnections >= _security.MaxConnectionsPerIp)
            {
                return "ERR max number of clients per IP address reached";
            }

            Interlocked.Increment(ref state.ActiveConnections);
            Interlocked.Increment(ref _totalConnections);
            return null;
        }
    }

    /// <summary>Releases a slot reserved by <see cref="TryAcceptConnection"/>.</summary>
    public void ReleaseConnection(string ip)
    {
        lock (_connectionsLock)
        {
            if (_states.TryGetValue(ip, out PerIpState? state))
            {
                Interlocked.Decrement(ref state.ActiveConnections);
            }

            Interlocked.Decrement(ref _totalConnections);
        }
    }

    /// <summary>Spends one command token for <paramref name="ip"/>.</summary>
    /// <returns><see langword="false"/> when the IP is over its rate limit.</returns>
    /// <remarks>
    /// Commands arrive on accepted connections, whose entries the sweep never removes.
    /// </remarks>
    public bool TryConsumeCommand(string ip) =>
        _security.RateLimitPerSecond <= 0 || GetState(ip).RateLimiter.TryConsume();

    private PerIpState GetState(string ip) =>
        _states.GetOrAdd(ip, _ => new PerIpState(
            new TokenBucketLimiter(Math.Max(_security.RateLimitBurst, 1), _security.RateLimitPerSecond, _time)));

    /// <summary>Drops entries of IPs without open connections. Caller holds the lock.</summary>
    private void SweepIdle()
    {
        foreach ((string ip, PerIpState state) in _states)
        {
            if (Volatile.Read(ref state.ActiveConnections) == 0)
            {
                _states.TryRemove(ip, out _);
            }
        }

        // Amortise: if most entries are live, don't sweep again on the very next connection.
        _nextSweepAt = Math.Max(SweepThreshold, _states.Count * 2);
    }

    private sealed class PerIpState(TokenBucketLimiter rateLimiter)
    {
        public int ActiveConnections;

        public TokenBucketLimiter RateLimiter { get; } = rateLimiter;
    }
}
