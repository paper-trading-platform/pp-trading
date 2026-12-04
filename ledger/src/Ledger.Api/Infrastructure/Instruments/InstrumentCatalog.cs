using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ledger.Api.Infrastructure.Instruments;

public enum InstrumentStatus
{
    Active,
    Disabled,
    Unknown,
}

/// <summary>
/// Asks market-data-api whether a symbol exists and is tradable: `GET {MARKET_DATA_API_URL}/instruments/{symbol}` (E6.5). The question is asked
/// before the order's transaction, never inside it, so a slow answer never holds an account lock. Fail closed: a timeout (2 s), a network error, a
/// 5xx or an answer that is not the contract's throws <see cref="DependencyUnavailableException"/> and is never cached. The positive answers are
/// kept for a while (60 s by default) and a 404 for 10 s at most, so a typo cannot hammer market-data-api.
/// </summary>
public sealed partial class InstrumentCatalog(MarketDataHttp http, string baseUrl, TimeSpan cacheFor, TimeProvider clock)
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan UnknownCacheFor = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, (InstrumentStatus Status, DateTimeOffset Until)> _cache = new();

    [GeneratedRegex(@"^[A-Z0-9]{2,20}\z")]
    private static partial Regex SymbolPattern();

    public async Task<InstrumentStatus> GetAsync(string symbol, CancellationToken ct)
    {
        if (!SymbolPattern().IsMatch(symbol)) return InstrumentStatus.Unknown; // never put anything else into a URL
        var now = clock.GetUtcNow();
        if (_cache.TryGetValue(symbol, out var hit) && hit.Until > now) return hit.Status;

        var status = await AskAsync(symbol, ct);
        var keep = status == InstrumentStatus.Unknown ? UnknownCacheFor : cacheFor;
        if (keep > TimeSpan.Zero)
        {
            if (_cache.Count > 5000) _cache.Clear(); // the symbols are validated, but the cache stays bounded anyway
            _cache[symbol] = (status, now + keep);
        }
        return status;
    }

    private async Task<InstrumentStatus> AskAsync(string symbol, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CallTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + "/instruments/" + Uri.EscapeDataString(symbol));
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await http.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return InstrumentStatus.Unknown;
            if (!response.IsSuccessStatusCode) throw new DependencyUnavailableException("market-data-api");
            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var document = await JsonDocument.ParseAsync(body, cancellationToken: timeout.Token);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("symbol", out var answered) || answered.ValueKind != JsonValueKind.String || answered.GetString() != symbol
                || !document.RootElement.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String)
                throw new DependencyUnavailableException("market-data-api");
            return status.GetString() switch
            {
                "active" => InstrumentStatus.Active,
                "disabled" => InstrumentStatus.Disabled,
                _ => throw new DependencyUnavailableException("market-data-api"),
            };
        }
        catch (DependencyUnavailableException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // the caller left: not a failure of market-data-api
        }
        catch (Exception)
        {
            throw new DependencyUnavailableException("market-data-api"); // a timeout, a refused connection or an unreadable body: all the same, and no detail
        }
    }
}
