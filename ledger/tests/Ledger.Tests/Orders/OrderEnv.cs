using System.Net;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using Ledger.Api.Infrastructure.Instruments;
using Ledger.Tests.Accounts;
using Ledger.Tests.Persistence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using Testcontainers;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Ledger.Tests.Orders;

/// <summary>One real Valkey (the compose image) for the order tests; each test uses its own symbol, so no test sees another's prices.</summary>
public sealed class ValkeyFixture : IAsyncLifetime
{
    private IContainer _container = null!;
    public string Connection { get; private set; } = "";

    public async Task InitializeAsync()
    {
        _container = new ContainerBuilder("valkey/valkey:8.0.2-alpine")
            .WithPortBinding(6379, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("valkey-cli", "ping"))
            .Build();
        await _container.StartAsync();
        Connection = $"{_container.Hostname}:{_container.GetMappedPublicPort(6379)}";
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}

[CollectionDefinition(Name)]
public sealed class OrdersCollection : ICollectionFixture<PostgresFixture>, ICollectionFixture<ValkeyFixture>
{
    public const string Name = "orders";
}

/// <summary>What market-data-api answers at GET /instruments/{symbol}, as the test sets it.</summary>
public sealed class StubMarketData : HttpMessageHandler
{
    private readonly object _lock = new();
    private readonly Dictionary<string, (HttpStatusCode Status, string Body)> _answers = [];
    public bool Down { get; set; }
    public TimeSpan Delay { get; set; }
    public List<string> Requests { get; } = [];

    public void Set(string symbol, string status = "active") => _answers[symbol] = (HttpStatusCode.OK,
        JsonSerializer.Serialize(new { symbol, name = symbol, exchange = "BINANCE", currency = "USD", tickSize = "0.01000000", status, latestPrice = (string?)null, asOf = (string?)null, dayChange = (string?)null, dayChangeBps = (int?)null }));

    public void SetRaw(string symbol, HttpStatusCode status, string body) => _answers[symbol] = (status, body);

    public int Calls(string symbol) { lock (_lock) return Requests.Count(r => r.EndsWith("/instruments/" + symbol, StringComparison.Ordinal)); }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (_lock) Requests.Add(request.RequestUri!.AbsolutePath);
        if (Delay > TimeSpan.Zero) await Task.Delay(Delay, cancellationToken);
        if (Down) throw new HttpRequestException("market-data-api is down");
        var symbol = request.RequestUri!.AbsolutePath.Split('/').Last();
        if (!_answers.TryGetValue(symbol, out var answer))
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{\"type\":\"urn:pptrade:problem:not-found\",\"title\":\"x\",\"status\":404}", Encoding.UTF8, "application/problem+json") };
        return new HttpResponseMessage(answer.Status) { Content = new StringContent(answer.Body, Encoding.UTF8, "application/json") };
    }
}

/// <summary>The ledger with a real PostgreSQL, a real Valkey and a stub market-data-api, and helpers to place orders and read what was stored.</summary>
public sealed class OrderEnv : IAsyncDisposable
{
    public LedgerEnv Ledger { get; private set; } = null!;
    public StubMarketData MarketData { get; } = new();
    public string Symbol { get; } = "T" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
    public string Redis { get; private set; } = "";
    private ConnectionMultiplexer? _redis;

    public static async Task<OrderEnv> CreateAsync(PostgresFixture pg, ValkeyFixture valkey, string? slippage = null, string? redisOverride = null, string? cacheSeconds = null, string? kafka = null, string? aspNetCoreLogLevel = null)
    {
        var env = new OrderEnv { Redis = redisOverride ?? valkey.Connection };
        env.Ledger = await LedgerEnv.CreateAsync(pg, configure: (_, b) =>
        {
            b.UseSetting("MARKET_DATA_API_URL", "http://market-data.test");
            b.UseSetting("LEDGER_REDIS_CONNECTION", env.Redis);
            if (slippage is not null) b.UseSetting("LEDGER_SLIPPAGE_BPS", slippage);
            if (cacheSeconds is not null) b.UseSetting("LEDGER_INSTRUMENT_CACHE_SECONDS", cacheSeconds);
            if (aspNetCoreLogLevel is not null) b.UseSetting("Logging:LogLevel:Microsoft.AspNetCore", aspNetCoreLogLevel);
            if (kafka is not null)
            {
                b.UseSetting("LEDGER_KAFKA_BOOTSTRAP_SERVERS", kafka);
                b.UseSetting("LEDGER_RELAY_POLL_MS", "50");
            }
            b.ConfigureTestServices(s => s.AddSingleton(new MarketDataHttp(new HttpClient(env.MarketData))));
        });
        env._redis = await ConnectionMultiplexer.ConnectAsync(valkey.Connection + ",allowAdmin=true"); // admin: INFO, for ValkeyLookupsAsync
        env.MarketData.Set(env.Symbol);
        return env;
    }

    public Guid Alice => Ledger.Alice;
    public Guid Bob => Ledger.Bob;

    public Task SetPriceAsync(string price, string? symbol = null, long tsUs = 1_767_362_400_000_000, long seq = 1) =>
        _redis!.GetDatabase().HashSetAsync("price:latest:" + (symbol ?? Symbol), [new("price", price), new("tsUs", tsUs), new("seq", seq)]);

    /// <summary>
    /// HGET calls Valkey has served so far (`cmdstat_hget` in `INFO commandstats`). Only HGET counts: not the test's own HSETs and not the client
    /// library's tiebreaker GETs. Tests in one collection run one at a time, so the difference over a request is the number of prices it read.
    /// </summary>
    public async Task<long> ValkeyHgetsAsync()
    {
        var info = await _redis!.GetServer(_redis.GetEndPoints()[0]).InfoAsync("commandstats");
        var hget = info.SelectMany(g => g).FirstOrDefault(kv => kv.Key == "cmdstat_hget").Value;
        return hget is null ? 0 : long.Parse(hget.Split(',').First(part => part.StartsWith("calls=", StringComparison.Ordinal))["calls=".Length..]);
    }

    public Task SetRawPriceAsync(string value) =>
        _redis!.GetDatabase().HashSetAsync("price:latest:" + Symbol, [new("price", value), new("tsUs", 1), new("seq", 1)]);

    public string Token(Guid user, params string[] perms) => Tokens.Mint(Ledger.Key, user, Ledger.Time.GetUtcNow(), perms: perms.Length == 0 ? ["orders:write"] : perms);

    public object Body(string side, string quantity, string? symbol = null) => new { type = "market", symbol = symbol ?? Symbol, side, quantity };

    public static string NewKey() => "k" + Guid.NewGuid().ToString("N");

    /// <summary>POST /orders with the caller's token (orders:write unless told otherwise) and a fresh idempotency key unless one is given.</summary>
    public async Task<Reply> PlaceAsync(Guid user, object body, string? key = null, string? token = null, bool noKey = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/orders") { Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + (token ?? Token(user)));
        if (!noKey) request.Headers.TryAddWithoutValidation("Idempotency-Key", key ?? NewKey());
        using var response = await Ledger.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();
        var json = raw.Length == 0 ? default : JsonDocument.Parse(raw).RootElement.Clone();
        return new Reply((int)response.StatusCode, json, raw, response.Headers, response.Content.Headers);
    }

    public Task<Reply> BuyAsync(Guid user, string quantity, string? key = null) => PlaceAsync(user, Body("buy", quantity), key);
    public Task<Reply> SellAsync(Guid user, string quantity, string? key = null) => PlaceAsync(user, Body("sell", quantity), key);

    public Task<long> CashAsync(Guid user) => Ledger.ScalarAsync<long>("SELECT cash_micro FROM accounts WHERE id = @a", ("a", user));
    public Task<long> CountAsync(string table, Guid? account = null) =>
        account is null ? Ledger.ScalarAsync<long>($"SELECT count(*) FROM {table}") : Ledger.ScalarAsync<long>($"SELECT count(*) FROM {table} WHERE account_id = @a", ("a", account.Value));

    public async Task<(long Quantity, long Cost, long Realized)> PositionAsync(Guid user)
    {
        await using var c = new Npgsql.NpgsqlConnection(Ledger.ConnectionString);
        await c.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand("SELECT quantity, cost_basis_micro, realized_pnl_micro FROM positions WHERE account_id = @a AND symbol = @s", c);
        cmd.Parameters.AddWithValue("a", user);
        cmd.Parameters.AddWithValue("s", Symbol);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)) : (0, 0, 0);
    }

    /// <summary>Counts of every table a market order writes, for "nothing was written" checks.</summary>
    public async Task<string> SnapshotAsync() => string.Join(",", await Task.WhenAll(
        new[] { "orders", "fills", "ledger_entries", "outbox", "idempotency_keys" }.Select(async t => t + "=" + await CountAsync(t))))
        + ",cash=" + string.Join("/", await Task.WhenAll(new[] { Alice, Bob }.Select(async u => await Ledger.ScalarAsync<long>("SELECT coalesce((SELECT cash_micro FROM accounts WHERE id = @a), -1)", ("a", u)))));

    // ---- independent arithmetic for the expected values (ADR-010), in BigInteger, not the production code ----
    public static long ExpectedExecPrice(long priceUnits, int bps, bool buy) =>
        (long)(buy ? CeilDiv((BigInteger)priceUnits * (10_000 + bps), 10_000) : (BigInteger)priceUnits * (10_000 - bps) / 10_000);

    public static long ExpectedNotional(long priceUnits, long qtyUnits, bool buy) =>
        (long)(buy ? CeilDiv((BigInteger)priceUnits * qtyUnits, 10_000_000_000) : (BigInteger)priceUnits * qtyUnits / 10_000_000_000);

    public static BigInteger CeilDiv(BigInteger a, BigInteger b) => (a + b - 1) / b;

    public static string Format8(long units) => $"{units / 100_000_000}.{units % 100_000_000:D8}";

    public static long Units(string text) => long.Parse(text.Replace(".", ""));

    public static JsonSchema EventSchema { get; } = LoadEventSchema();

    private static JsonSchema LoadEventSchema()
    {
        var options = new BuildOptions { SchemaRegistry = new SchemaRegistry() };
        JsonSchema.FromText(File.ReadAllText(ContractFiles.Find("contracts/events/schemas/common.schema.json")), options);
        return JsonSchema.FromText(File.ReadAllText(ContractFiles.Find("contracts/events/schemas/order-events.v1.schema.json")), options);
    }

    public static bool Valid(JsonSchema schema, JsonNode node) => schema.Evaluate(JsonSerializer.SerializeToElement(node), new EvaluationOptions { OutputFormat = OutputFormat.List }).IsValid;

    public async ValueTask DisposeAsync()
    {
        _redis?.Dispose();
        await Ledger.DisposeAsync();
    }
}
