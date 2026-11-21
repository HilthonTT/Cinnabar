using Cinnabar.Protocol;

namespace Cinnabar.IntegrationTests;

/// <summary>Resource limits and hardening that protect the server from its clients.</summary>
public sealed class SecurityTests : IAsyncLifetime
{
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartAsync();

    public async Task DisposeAsync() => await _server.DisposeAsync();

    [Fact]
    public async Task Psync_InsideMulti_IsRefusedAndAbortsExec()
    {
        await using RawConnection connection = await RawConnection.ConnectAsync(_server.Port);

        (await connection.CommandAsync("MULTI")).AsString().Should().Be("OK");
        (await connection.CommandAsync("PSYNC", "?", "-1")).Text.Should().Contain("not allowed inside a transaction");
        (await connection.CommandAsync("EXEC")).Text.Should().StartWith("EXECABORT");
    }

    [Fact]
    public async Task SubscriberThatStopsReading_IsDisconnected()
    {
        await using RawConnection subscriber = await RawConnection.ConnectAsync(_server.Port);
        (await subscriber.CommandAsync("SUBSCRIBE", "firehose")).AsArray().Should().HaveCount(3);

        // The subscriber never reads again. Its pending output passes the 32 MB limit after
        // roughly 32 messages of 1 MB (plus whatever the socket buffers absorb).
        string payload = new('x', 1024 * 1024);
        long delivered = 1;
        for (int i = 0; i < 200 && delivered > 0; i++)
        {
            delivered = await _server.Client.PublishAsync("firehose", payload);
        }

        delivered.Should().Be(0, "the slow subscriber was dropped instead of buffering without limit");
    }

    [Fact]
    public async Task SRandMember_WithHugeNegativeCount_IsRefused()
    {
        await _server.Client.ExecuteAsync("SADD", "tiny", "a");

        Func<Task> act = () => _server.Client.ExecuteAsync("SRANDMEMBER", "tiny", "-2000000000");

        (await act.Should().ThrowAsync<Cinnabar.Client.RedisException>()).Which.Message.Should().Contain("out of range");
    }

    [Fact]
    public async Task LRem_WithMinimumCount_RemovesFromTheTail()
    {
        await _server.Client.ExecuteAsync("RPUSH", "l", "x", "y", "x");

        RespValue removed = await _server.Client.ExecuteAsync("LREM", "l", long.MinValue.ToString(System.Globalization.CultureInfo.InvariantCulture), "x");

        removed.AsLong().Should().Be(2);
    }

    [Fact]
    public async Task ForgedReplicaAck_BeyondTheMasterOffset_DoesNotSatisfyWait()
    {
        await using RawConnection client = await RawConnection.ConnectAsync(_server.Port);
        (await client.CommandAsync("SET", "a", "1")).AsString().Should().Be("OK");

        // A fake replica claims to have applied far more than was ever sent.
        await using RawConnection fake = await RawConnection.ConnectAsync(_server.Port);
        await fake.SendAsync("PSYNC", "?", "-1");
        await fake.SendAsync("REPLCONF", "ACK", long.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture));

        // Wait until the ACK is recorded: it covers everything up to now.
        long caughtUp = 0;
        for (int i = 0; i < 100 && caughtUp == 0; i++)
        {
            caughtUp = (await client.CommandAsync("WAIT", "1", "20")).AsLong();
        }

        caughtUp.Should().Be(1);

        // A later write was never acknowledged, so WAIT must not count the fake replica.
        (await client.CommandAsync("SET", "b", "2")).AsString().Should().Be("OK");
        (await client.CommandAsync("WAIT", "1", "200")).AsLong().Should().Be(0);
    }
}

public sealed class SecretRedactionTests : IAsyncLifetime
{
    private const string Password = "s3cret";

    private TestServer _server = null!;

    public async Task InitializeAsync() =>
        _server = await TestServer.StartAsync(
            s =>
            {
                s.Security.RequirePass = Password;
                s.Replication.MasterAuth = "upstream-secret";
            },
            Password);

    public async Task DisposeAsync() => await _server.DisposeAsync();

    [Fact]
    public async Task ConfigGet_DoesNotRevealPasswords()
    {
        List<string?> values = await _server.Client.ConfigGetAsync("*");

        values.Should().NotContain(Password).And.NotContain("upstream-secret");
        (await _server.Client.ConfigGetAsync("requirepass")).Should().Equal("requirepass", "<redacted>");
    }
}
