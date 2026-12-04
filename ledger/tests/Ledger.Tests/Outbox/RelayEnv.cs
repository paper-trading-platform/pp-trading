using System.Text.Json;
using Ledger.Api.Infrastructure.Outbox;
using Ledger.Tests.Persistence;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Ledger.Tests.Outbox;

/// <summary>A publisher the test controls: it records what it was given, can fail on chosen rows, and can wait for the test.</summary>
public sealed class FakePublisher : IEventPublisher
{
    private readonly object _lock = new();
    public List<OutboxMessage> Published { get; } = [];
    public HashSet<long> FailIds { get; } = [];
    public Func<OutboxMessage, Task>? Before { get; set; }
    public int Attempts { get; private set; }

    public async Task PublishAsync(OutboxMessage message, CancellationToken ct)
    {
        lock (_lock) Attempts++;
        if (Before is not null) await Before(message);
        lock (_lock)
        {
            if (FailIds.Contains(message.Id)) throw new InvalidOperationException("the broker refused the message");
            Published.Add(message);
        }
    }

    public long[] Ids { get { lock (_lock) return Published.Select(m => m.Id).ToArray(); } }
}

/// <summary>The relay against a real PostgreSQL: rows are inserted with ids the test chooses, and logs are captured.</summary>
public sealed class RelayEnv : IAsyncDisposable
{
    public string ConnectionString { get; private set; } = "";
    public Accounts.LogSink Logs { get; } = new();
    public ILogger Logger { get; }

    public static readonly RelayOptions Fast = new(Batch: 100, Poll: TimeSpan.FromMilliseconds(20), BackoffStart: TimeSpan.FromMilliseconds(20), BackoffMax: TimeSpan.FromMilliseconds(100), StandbyRetry: TimeSpan.FromMilliseconds(50));

    private RelayEnv() => Logger = Logs.CreateLogger("relay");

    public static async Task<RelayEnv> CreateAsync(PostgresFixture pg)
    {
        var env = new RelayEnv { ConnectionString = await pg.NewDatabaseAsync() };
        await Ledger.Api.Infrastructure.LedgerDatabase.MigrateAsync(env.ConnectionString);
        return env;
    }

    public static string Envelope(long id, Guid account, string? marker = null) => JsonSerializer.Serialize(new
    {
        eventId = Guid.NewGuid().ToString("D"),
        type = "OrderFilled",
        version = 1,
        occurredAt = "2026-01-02T12:00:00Z",
        payload = new { orderId = Guid.NewGuid().ToString("D"), accountId = account.ToString("D"), symbol = marker ?? "BTCUSDT", side = "buy", orderType = "market", sequence = id, fillId = Guid.NewGuid().ToString("D"), price = "1.00000000", quantity = "1.00000000", notional = "1.000000" },
    });

    public async Task InsertAsync(long id, Guid account, string topic = "order-events", string? marker = null, NpgsqlConnection? on = null)
    {
        var own = on is null;
        var c = on ?? new NpgsqlConnection(ConnectionString);
        if (own) await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO outbox (id, topic, key, payload) VALUES (@i, @t, @k, @p::jsonb)", c);
        cmd.Parameters.AddWithValue("i", id);
        cmd.Parameters.AddWithValue("t", topic);
        cmd.Parameters.AddWithValue("k", account.ToString("D"));
        cmd.Parameters.AddWithValue("p", Envelope(id, account, marker));
        await cmd.ExecuteNonQueryAsync();
        if (own) await c.DisposeAsync();
    }

    public async Task<T> ScalarAsync<T>(string sql)
    {
        await using var c = new NpgsqlConnection(ConnectionString);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    public Task ExecuteAsync(string sql) => ScalarAsyncOrNone(sql);

    private async Task ScalarAsyncOrNone(string sql)
    {
        await using var c = new NpgsqlConnection(ConnectionString);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync();
    }

    public Task<long> UnpublishedAsync() => ScalarAsync<long>("SELECT count(*) FROM outbox WHERE published_at IS NULL");

    public OutboxRelay Relay(IEventPublisher publisher, RelayOptions? options = null) => new(ConnectionString, publisher, options ?? Fast, Logger);

    public OutboxRelayLoop Loop(IEventPublisher publisher, RelayOptions? options = null) => new(ConnectionString, publisher, options ?? Fast, Logger);

    public async Task WaitAsync(Func<Task<bool>> condition, int seconds = 15)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < end)
        {
            if (await condition()) return;
            await Task.Delay(25);
        }
        throw new TimeoutException("the condition was not met in time");
    }

    public ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        return ValueTask.CompletedTask;
    }
}
