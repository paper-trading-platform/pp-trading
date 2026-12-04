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

    public async Task<Price?> GetAsync(string symbol, CancellationToken ct)
    {
        if (!SymbolPattern().IsMatch(symbol)) return null;
        string? text;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CallTimeout);
        try
        {
            var multiplexer = await Connection().WaitAsync(timeout.Token);
            var value = await multiplexer.GetDatabase().HashGetAsync("price:latest:" + symbol, "price").WaitAsync(timeout.Token);
            text = value.IsNull ? null : (string?)value;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is RedisException or TimeoutException or InvalidOperationException or AggregateException or OperationCanceledException)
        {
            throw new DependencyUnavailableException("valkey"); // no address, no key, no detail
        }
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
