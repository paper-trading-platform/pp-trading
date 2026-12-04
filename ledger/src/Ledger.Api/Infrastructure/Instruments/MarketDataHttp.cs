namespace Ledger.Api.Infrastructure.Instruments;

/// <summary>The HTTP client that asks market-data-api about an instrument (no redirects). A type of its own so that tests can give it a fake.</summary>
public sealed record MarketDataHttp(HttpClient Client)
{
    public static MarketDataHttp Create() => new(new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2) }) { Timeout = Timeout.InfiniteTimeSpan });
}
