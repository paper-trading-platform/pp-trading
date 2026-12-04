using System.Text.RegularExpressions;
using Ledger.Api.Domain.Money;

namespace Ledger.Api.Infrastructure;

/// <summary>
/// The order flow's settings, from the environment only (E6.5): `LEDGER_SLIPPAGE_BPS` (an integer 0 to 9999, default 5), `LEDGER_INSTRUMENT_CACHE_SECONDS`
/// (default 60), `MARKET_DATA_API_URL` and `LEDGER_REDIS_CONNECTION`. A slippage that is not valid stops the service at start; the error names the variable
/// and never its value.
/// </summary>
public sealed partial record OrderSettings(BasisPoints Slippage, TimeSpan InstrumentCache, string MarketDataUrl, string RedisConnection)
{
    public const int DefaultSlippageBps = 5;

    [GeneratedRegex(@"^[0-9]{1,4}\z")]
    private static partial Regex Digits();

    /// <summary>The settings, or null with the name of the variable that is wrong (never its value).</summary>
    public static OrderSettings? TryRead(IConfiguration config, out string? badVariable)
    {
        badVariable = null;
        var slippageText = config["LEDGER_SLIPPAGE_BPS"];
        var slippage = DefaultSlippageBps;
        if (!string.IsNullOrWhiteSpace(slippageText))
        {
            if (!Digits().IsMatch(slippageText) || (slippage = int.Parse(slippageText, System.Globalization.CultureInfo.InvariantCulture)) > BasisPoints.Max)
            {
                badVariable = "LEDGER_SLIPPAGE_BPS";
                return null;
            }
        }
        var cacheText = config["LEDGER_INSTRUMENT_CACHE_SECONDS"];
        var cache = 60;
        if (!string.IsNullOrWhiteSpace(cacheText) && (!Digits().IsMatch(cacheText) || (cache = int.Parse(cacheText, System.Globalization.CultureInfo.InvariantCulture)) < 0))
        {
            badVariable = "LEDGER_INSTRUMENT_CACHE_SECONDS";
            return null;
        }
        var url = config["MARKET_DATA_API_URL"];
        var redis = config["LEDGER_REDIS_CONNECTION"];
        return new OrderSettings(BasisPoints.FromUnits(slippage), TimeSpan.FromSeconds(cache),
            string.IsNullOrWhiteSpace(url) ? "http://market-data-api:8080" : url, string.IsNullOrWhiteSpace(redis) ? "valkey:6379" : redis);
    }
}
