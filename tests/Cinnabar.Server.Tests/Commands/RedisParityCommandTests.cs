using Cinnabar.Server.Tests.Infrastructure;

namespace Cinnabar.Server.Tests.Commands;

/// <summary>Replies that must match real Redis exactly.</summary>
public sealed class RedisParityCommandTests : DispatcherTestBase
{
    [Fact]
    public async Task Set_get_returns_the_previous_value()
    {
        (await Run("SET", "k", "1", "GET")).Should().Be("$-1\r\n");
        (await Run("SET", "k", "2", "GET")).Should().Be(Bulk("1"));
        (await Run("GET", "k")).Should().Be(Bulk("2"));
    }

    [Fact]
    public async Task Set_nx_get_returns_the_old_value_without_writing()
    {
        await Run("SET", "k", "old");

        (await Run("SET", "k", "new", "NX", "GET")).Should().Be(Bulk("old"));
        (await Run("GET", "k")).Should().Be(Bulk("old"));
    }

    [Fact]
    public async Task Set_get_on_a_non_string_is_wrongtype_and_writes_nothing()
    {
        await Run("RPUSH", "k", "a");

        (await Run("SET", "k", "v", "GET")).Should().StartWith("-WRONGTYPE");
        (await Run("TYPE", "k")).Should().Be("+list\r\n");
    }

    [Fact]
    public async Task Set_accepts_repeated_options_and_the_last_expiry_wins()
    {
        (await Run("SET", "k", "v", "NX", "NX")).Should().Be("+OK\r\n");
        (await Run("SET", "k", "v", "EX", "10", "EX", "20")).Should().Be("+OK\r\n");
        (await Run("TTL", "k")).Should().Be(":20\r\n");
    }

    [Theory]
    [InlineData("NX", "XX")]
    [InlineData("EX", "PX")]
    [InlineData("KEEPTTL", "EX")]
    public async Task Set_rejects_conflicting_options(string first, string second)
    {
        string[] Option(string name) => name == "KEEPTTL" ? [name] : [name, "10"];

        (await Run(["SET", "k", "v", .. Option(first), .. Option(second)])).Should().Be("-ERR syntax error\r\n");
    }

    [Fact]
    public async Task Auth_with_the_default_username_succeeds_without_a_password_configured()
    {
        (await Run("AUTH", "default", "anything")).Should().Be("+OK\r\n");
        (await Run("AUTH", "someone", "anything")).Should().StartWith("-WRONGPASS");
        (await Run("AUTH", "anything")).Should().StartWith("-ERR AUTH <password> called without any password");
    }

    [Fact]
    public async Task Zrange_by_rank_accepts_a_limit_that_does_not_limit()
    {
        await Run("ZADD", "z", "1", "a", "2", "b");

        (await Run("ZRANGE", "z", "0", "-1", "LIMIT", "0", "-1")).Should().Be(BulkArray("a", "b"));
        (await Run("ZRANGE", "z", "0", "-1", "LIMIT", "0", "1")).Should().StartWith("-ERR syntax error, LIMIT");
    }

    [Fact]
    public async Task Lpos_checks_the_option_name_before_its_value()
    {
        await Run("RPUSH", "k", "a");

        (await Run("LPOS", "k", "a", "FOO", "bar")).Should().Be("-ERR syntax error\r\n");
        (await Run("LPOS", "k", "a", "RANK", "-9223372036854775808")).Should().StartWith("-ERR value is out of range");
    }

    [Theory]
    [InlineData("0.1", "0.2", "0.3")]
    [InlineData("0", "1e15", "1000000000000000")]
    [InlineData("0", "0.00001", "0.00001")]
    [InlineData("0", "1e20", "100000000000000000000")]
    [InlineData("10.5", "-10.5", "0")]
    [InlineData("5", "-0.25", "4.75")]
    public async Task Incrbyfloat_formats_like_redis(string start, string delta, string expected)
    {
        await Run("SET", "k", start);

        (await Run("INCRBYFLOAT", "k", delta)).Should().Be(Bulk(expected));
        (await Run("HINCRBYFLOAT", "h", "f", start)).Should().NotStartWith("-");
        (await Run("HINCRBYFLOAT", "h", "f", delta)).Should().Be(Bulk(expected));
    }

    [Fact]
    public async Task Xrange_with_a_negative_count_is_empty()
    {
        await Run("XADD", "s", "1-1", "f", "v");

        (await Run("XRANGE", "s", "-", "+", "COUNT", "-1")).Should().Be("*0\r\n");
    }

    [Fact]
    public async Task Xclaim_force_starts_a_new_pending_entry_as_delivered_once()
    {
        await Run("XADD", "s", "1-1", "f", "v");
        await Run("XGROUP", "CREATE", "s", "g", "$");

        await Run("XCLAIM", "s", "g", "c", "0", "1-1", "FORCE", "JUSTID");

        (await Run("XPENDING", "s", "g", "-", "+", "10")).Should().EndWith(":1\r\n");
    }

    [Fact]
    public async Task Xclaim_ignores_a_negative_retrycount()
    {
        await Run("XADD", "s", "1-1", "f", "v");
        await Run("XGROUP", "CREATE", "s", "g", "0");
        await Run("XREADGROUP", "GROUP", "g", "c", "STREAMS", "s", ">");

        await Run("XCLAIM", "s", "g", "c", "0", "1-1", "RETRYCOUNT", "-1");

        (await Run("XPENDING", "s", "g", "-", "+", "10")).Should().EndWith(":2\r\n");
    }
}
