using System.Text.RegularExpressions;
using Ledger.Api.Domain.Money;
using StackExchange.Redis;

namespace Ledger.Api.Infrastructure.Prices;

/// <summary>
/// Reads tick-writer's published latest price (`HGETALL price:latest:&lt;SYMBOL&gt;`, contracts/read-models/README.md, ADR-008). The ledger only ever reads
/// this key and never writes Valkey. No key, or a `price` that is not a positive Price8 string, is "no price" (null). Valkey that cannot be reached
/// is <see cref="DependencyUnavailableException"/> (fail closed). There is no staleness check: the replay clock makes wall-clock age meaningless (ADR-017).
/// </summary>
public sealed partial class LatestPrices(Func<Task<IConnectionMultiplexer>> connect)
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(2);
    private readonly object _lock = new();
    private Task<IConnectionMultiplexer>? _connection;

    /// <summary>The connection, made once; a connection attempt that failed is forgotten, so the next order tries again.</summary>
    private Task<IConnectionMultiplexer> Connection()
    {
        lock (_lock)
        {
            if (_connection is null || _connection.IsFaulted || _connection.IsCanceled) _connection = connect();
            return _connection;
        }
    }

    [GeneratedRegex(@"^(0|[1-9][0-9]{0,10})\.[0-9]{8}\z")]
    private static partial Regex Price8();

    [GeneratedRegex(@"^[A-Z0-9]{2,20}\z")]
    private static partial Regex SymbolPattern();

    public static LatestPrices FromConnectionString(string configuration) => new(async () =>
    {
        var options = ConfigurationOptions.Parse(configuration);
        options.AbortOnConnectFail = false;
        options.ConnectTimeout = Math.Min(options.ConnectTimeout, 2000);
        options.AsyncTimeout = Math.Min(options.AsyncTimeout, 1500); // a stuck Valkey must not hold an order (and its database connection) for the default 5 seconds
        options.SyncTimeout = Math.Min(options.SyncTimeout, 1500);
        return await ConnectionMultiplexer.ConnectAsync(options);
    });

    public async Task<Price?> GetAsync(string symbol, CancellationToken ct) => (await GetManyAsync([symbol], ct))[symbol];

    /// <summary>
    /// The latest price of each symbol (E8.1): one HGET per distinct symbol, all sent at once on the one connection (the multiplexer pipelines
    /// them), under one 2-second limit. The answer has an entry for every symbol asked, null for "no price". The prices are not one atomic
    /// snapshot across symbols: tick-writer writes each key on its own. Any failure is <see cref="DependencyUnavailableException"/>.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, Price?>> GetManyAsync(IReadOnlyCollection<string> symbols, CancellationToken ct)
    {
        var answer = new Dictionary<string, Price?>(StringComparer.Ordinal);
        foreach (var symbol in symbols) answer[symbol] = null;
        var asked = answer.Keys.Where(s => SymbolPattern().IsMatch(s)).ToList();
        if (asked.Count == 0) return answer;

        RedisValue[] values;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CallTimeout);
        try
        {
            var multiplexer = await Connection().WaitAsync(timeout.Token);
            var db = multiplexer.GetDatabase();
            var all = Task.WhenAll(asked.Select(s => db.HashGetAsync("price:latest:" + s, "price")));
            _ = all.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default); // a fault after a timeout is observed, not left unobserved
            values = await all.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is RedisException or TimeoutException or InvalidOperationException or AggregateException or OperationCanceledException)
        {
            throw new DependencyUnavailableException("valkey"); // no address, no key, no detail
        }
        for (var i = 0; i < asked.Count; i++) answer[asked[i]] = Parse(values[i]);
        return answer;
    }

    private static Price? Parse(RedisValue value)
    {
        var text = value.IsNull ? null : (string?)value;
        if (text is null || !Price8().IsMatch(text)) return null;
        try
        {
            return Price.Parse(text); // zero, or beyond the long range at scale 8, is no price
        }
        catch (Exception e) when (e is ArgumentException or FormatException or OverflowException)
        {
            return null;
        }
    }
}
