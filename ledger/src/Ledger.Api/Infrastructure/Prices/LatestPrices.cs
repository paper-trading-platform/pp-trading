using System.Text.RegularExpressions;
using Ledger.Api.Domain.Money;
using StackExchange.Redis;

namespace Ledger.Api.Infrastructure.Prices;

/// <summary>
/// Reads tick-writer's published latest price (`HGETALL price:latest:&lt;SYMBOL&gt;`, contracts/read-models/README.md, ADR-008). The ledger only ever reads
/// this key and never writes Valkey. No key, or a `price` that is not a positive Price8 string, is "no price" (null). Valkey that cannot be reached
/// is <see cref="DependencyUnavailableException"/> (fail closed). There is no staleness check: the replay clock makes wall-clock age meaningless (ADR-017).
/// </summary>
public sealed partial class LatestPrices(Lazy<Task<IConnectionMultiplexer>> connection)
{
    [GeneratedRegex(@"^(0|[1-9][0-9]{0,10})\.[0-9]{8}\z")]
    private static partial Regex Price8();

    [GeneratedRegex(@"^[A-Z0-9]{2,20}\z")]
    private static partial Regex SymbolPattern();

    public static LatestPrices FromConnectionString(string configuration) => new(new Lazy<Task<IConnectionMultiplexer>>(async () =>
    {
        var options = ConfigurationOptions.Parse(configuration);
        options.AbortOnConnectFail = false;
        if (options.ConnectTimeout < 100) options.ConnectTimeout = 2000;
        return await ConnectionMultiplexer.ConnectAsync(options);
    }));

    public async Task<Price?> GetAsync(string symbol, CancellationToken ct)
    {
        if (!SymbolPattern().IsMatch(symbol)) return null;
        string? text;
        try
        {
            var multiplexer = await connection.Value.WaitAsync(ct);
            var value = await multiplexer.GetDatabase().HashGetAsync("price:latest:" + symbol, "price").WaitAsync(ct);
            text = value.IsNull ? null : (string?)value;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is RedisException or TimeoutException or InvalidOperationException or AggregateException)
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
