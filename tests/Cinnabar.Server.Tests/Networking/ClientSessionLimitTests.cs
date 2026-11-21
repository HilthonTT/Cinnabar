using Cinnabar.Server.Commands;
using Cinnabar.Server.Networking;

namespace Cinnabar.Server.Tests.Networking;

public sealed class ClientSessionLimitTests
{
    [Fact]
    public async Task Transaction_queue_is_capped_by_bytes()
    {
        await using var session = new ClientSession(socket: null, requiresAuthentication: false);
        session.BeginTransaction();
        string megabyte = new('x', 1024 * 1024);

        int queued = 0;
        while (session.TryEnqueue(new Command("SET", "k", megabyte)))
        {
            queued++;
        }

        queued.Should().BeLessThanOrEqualTo((int)(ClientSession.MaxQueuedBytes / megabyte.Length));
        session.EndTransaction().Should().HaveCount(queued);

        session.BeginTransaction();
        session.TryEnqueue(new Command("SET", "k", megabyte)).Should().BeTrue("a new transaction starts empty");
    }

    [Fact]
    public async Task Transaction_queue_is_capped_by_count()
    {
        await using var session = new ClientSession(socket: null, requiresAuthentication: false);
        session.BeginTransaction();

        for (int i = 0; i < ClientSession.MaxQueuedCommands; i++)
        {
            session.TryEnqueue(new Command("PING", [])).Should().BeTrue();
        }

        session.TryEnqueue(new Command("PING", [])).Should().BeFalse();
    }
}
