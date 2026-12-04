using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ledger.Tests.Accounts;
using Ledger.Tests.Persistence;
using Npgsql;

namespace Ledger.Tests.Orders;

/// <summary>E6.5: POST /orders for market orders, against a real PostgreSQL and a real Valkey, with real parallel requests.</summary>
[Collection(OrdersCollection.Name)]
public class MarketOrderTests(PostgresFixture pg, ValkeyFixture valkey)
{
    private Task<OrderEnv> NewAsync(string? slippage = null) => OrderEnv.CreateAsync(pg, valkey, slippage);

    private static string Problem(Reply r) => r.Body.GetProperty("type").GetString()!;

    // ---------------------------------------------------------------- happy paths

    [Fact]
    public async Task A_buy_costs_exactly_the_rounded_up_notional_and_writes_one_of_everything()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        var reply = await env.BuyAsync(env.Alice, "2.00000000");

        Assert.Equal(201, reply.Status);
        Assert.Equal("/orders/" + reply.Body.GetProperty("id").GetString(), reply.Headers.Location!.OriginalString);
        // 100.00000000 + 5 bps = 100.05000000; x 2 = 200.100000 USD
        Assert.Equal("100.05000000", reply.Body.GetProperty("fill").GetProperty("price").GetString());
        Assert.Equal("200.100000", reply.Body.GetProperty("fill").GetProperty("notional").GetString());
        Assert.Equal(5, reply.Body.GetProperty("fill").GetProperty("slippageBps").GetInt32());
        Assert.Equal("filled", reply.Body.GetProperty("status").GetString());
        Assert.Equal(2, reply.Body.GetProperty("orderVersion").GetInt32());
        Assert.Equal(100_000_000_000 - 200_100_000, await env.CashAsync(env.Alice));
        Assert.Equal(1, await env.CountAsync("orders"));
        Assert.Equal(1, await env.CountAsync("fills"));
        Assert.Equal(1, await env.CountAsync("outbox"));
        Assert.Equal(1, await env.Ledger.ScalarAsync<long>("SELECT count(*) FROM ledger_entries WHERE kind = 'buy_fill' AND amount_micro = -200100000 AND order_id IS NOT NULL AND fill_id IS NOT NULL"));
        Assert.Equal((200_000_000L, 200_100_000L, 0L), await env.PositionAsync(env.Alice));
        Assert.Equal((short)5, await env.Ledger.ScalarAsync<short>("SELECT slippage_bps FROM fills"));
    }

    [Fact]
    public async Task The_201_body_has_exactly_the_contracts_Order_shape()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("65432.10987654");
        var reply = await env.BuyAsync(env.Alice, "0.12345678");
        Assert.Equal(201, reply.Status);
        var schema = ContractFiles.Schema("contracts/openapi/ledger.yaml", "Order");
        var result = schema.Evaluate(reply.Body, new Json.Schema.EvaluationOptions { OutputFormat = Json.Schema.OutputFormat.List });
        Assert.True(result.IsValid, reply.Raw);
        Assert.Equal("application/json", reply.ContentHeaders.ContentType!.MediaType);
    }

    [Fact]
    public async Task Rounding_has_a_remainder_and_goes_against_the_trader_on_both_sides()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("65432.10987654");
        var buy = await env.BuyAsync(env.Alice, "0.12345678");
        var exec = OrderEnv.ExpectedExecPrice(OrderEnv.Units("65432.10987654"), 5, buy: true);
        var notional = OrderEnv.ExpectedNotional(exec, OrderEnv.Units("0.12345678"), buy: true);
        Assert.Equal(OrderEnv.Format8(exec), buy.Body.GetProperty("fill").GetProperty("price").GetString());
        Assert.Equal(100_000_000_000 - notional, await env.CashAsync(env.Alice));

        var sell = await env.SellAsync(env.Alice, "0.12345678");
        var sellExec = OrderEnv.ExpectedExecPrice(OrderEnv.Units("65432.10987654"), 5, buy: false);
        var sellNotional = OrderEnv.ExpectedNotional(sellExec, OrderEnv.Units("0.12345678"), buy: false);
        Assert.Equal(201, sell.Status);
        Assert.Equal(100_000_000_000 - notional + sellNotional, await env.CashAsync(env.Alice));
        Assert.True(sellNotional < notional); // the round trip always costs the trader
    }

    [Fact]
    public async Task A_one_unit_buy_costs_one_micro_dollar_never_zero()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("1.00000001");
        var reply = await env.BuyAsync(env.Alice, "0.00000001");
        Assert.Equal(201, reply.Status);
        Assert.Equal("0.000001", reply.Body.GetProperty("fill").GetProperty("notional").GetString());
        Assert.Equal(100_000_000_000 - 1, await env.CashAsync(env.Alice));
    }

    [Fact]
    public async Task A_sell_worth_less_than_one_micro_dollar_is_refused_and_stores_nothing()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("1.00000001");
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "0.00000001")).Status);
        var before = await env.SnapshotAsync();
        var key = OrderEnv.NewKey();
        var reply = await env.SellAsync(env.Alice, "0.00000001", key);
        Assert.Equal(400, reply.Status);
        Assert.Equal("urn:pptrade:problem:validation", Problem(reply));
        Assert.Equal(before, await env.SnapshotAsync());
    }

    [Fact]
    public async Task A_sell_pays_the_rounded_down_notional_and_realized_pnl_follows_average_cost()
    {
        await using var env = await NewAsync("0");
        // two buys at different prices: 1.00000000 at 100 and 3.00000000 at 200 (no slippage) -> cost 700 USD for 4
        await env.SetPriceAsync("100.00000000");
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "1.00000000")).Status);
        await env.SetPriceAsync("200.00000000", seq: 2);
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "3.00000000")).Status);
        Assert.Equal((400_000_000L, 700_000_000L, 0L), await env.PositionAsync(env.Alice));

        // sell 1 at 300: average cost 175 -> realized 125
        await env.SetPriceAsync("300.00000000", seq: 3);
        var sell = await env.SellAsync(env.Alice, "1.00000000");
        Assert.Equal(201, sell.Status);
        Assert.Equal("300.000000", sell.Body.GetProperty("fill").GetProperty("notional").GetString());
        Assert.Equal((300_000_000L, 525_000_000L, 125_000_000L), await env.PositionAsync(env.Alice));
        Assert.Equal(1, await env.Ledger.ScalarAsync<long>("SELECT count(*) FROM ledger_entries WHERE kind = 'sell_fill' AND amount_micro = 300000000"));

        // sell the rest at 100: removes exactly the remaining cost basis, realized 300 - 525 = -225 -> total -100
        await env.SetPriceAsync("100.00000000", seq: 4);
        var rest = await env.SellAsync(env.Alice, "3.00000000");
        Assert.Equal(201, rest.Status);
        Assert.Equal((0L, 0L, -100_000_000L), await env.PositionAsync(env.Alice));
    }

    [Fact]
    public async Task A_partial_sell_rounds_the_cost_removed_up()
    {
        await using var env = await NewAsync("0");
        await env.SetPriceAsync("1.00000000");
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "3.00000000")).Status); // cost 3.000000 for 3
        // sell 1 share of 3 whose cost is 3.000001 would be inexact; make the cost indivisible: buy 1 more at a price giving cost 1 micro more
        await env.SetPriceAsync("1.00000001", seq: 2);
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "0.00000001")).Status); // +1 micro (ceil), quantity 3.00000001
        var (q, cost, _) = await env.PositionAsync(env.Alice);
        Assert.Equal(300_000_001L, q);
        Assert.Equal(3_000_001L, cost);
        await env.SetPriceAsync("5.00000000", seq: 3);
        Assert.Equal(201, (await env.SellAsync(env.Alice, "1.00000000")).Status);
        var (_, costAfter, realized) = await env.PositionAsync(env.Alice);
        // removed = ceil(3_000_001 * 100_000_000 / 300_000_001) = ceil(1_000_000.33) = 1_000_001 (rounding down would give 1_000_000)
        Assert.Equal(3_000_001L - 1_000_001L, costAfter);
        Assert.Equal(5_000_000L - 1_000_001L, realized);
    }

    // ---------------------------------------------------------------- refusals

    [Fact]
    public async Task A_buy_above_the_free_cash_is_refused_and_exact_spend_works()
    {
        await using var env = await NewAsync("0");
        await env.SetPriceAsync("100000.00000000");
        var before = await env.SnapshotAsync();
        var key = OrderEnv.NewKey();
        var refused = await env.BuyAsync(env.Alice, "1.00000001", key); // one unit of quantity more than the cash buys
        Assert.Equal(422, refused.Status);
        Assert.Equal("urn:pptrade:problem:insufficient-cash", Problem(refused));
        Assert.Contains("100000.001000 USD", refused.Body.GetProperty("detail").GetString()); // what it needs
        Assert.Contains("100000.000000 USD is available", refused.Body.GetProperty("detail").GetString());
        // refused: the account exists (created by the first call? no: the whole transaction rolled back)
        Assert.Equal(0, await env.CountAsync("orders"));
        Assert.Equal(0, await env.CountAsync("fills"));
        Assert.Equal(0, await env.CountAsync("outbox"));
        Assert.Equal(0, await env.CountAsync("idempotency_keys"));
        Assert.Equal(1, await env.CountAsync("accounts")); // the lazy account is created before the gate (the key row needs it) and stays
        Assert.Equal(1, await env.CountAsync("ledger_entries")); // its deposit only
        _ = before;

        var exact = await env.BuyAsync(env.Alice, "1.00000000", key); // the same key works after a refusal
        Assert.Equal(201, exact.Status);
        Assert.Equal(0, await env.CashAsync(env.Alice));
        Assert.Equal(422, (await env.BuyAsync(env.Alice, "0.00000001")).Status); // nothing left
    }

    [Fact]
    public async Task A_sell_needs_free_shares_not_just_shares()
    {
        await using var env = await NewAsync("0");
        await env.SetPriceAsync("10.00000000");
        Assert.Equal(422, (await env.SellAsync(env.Alice, "1.00000000")).Status); // no account, no position
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "2.00000000")).Status);
        var tooMany = await env.SellAsync(env.Alice, "2.00000001");
        Assert.Equal(422, tooMany.Status);
        Assert.Equal("urn:pptrade:problem:insufficient-position", Problem(tooMany));

        // 1.5 of the 2 are committed to a limit order (set up by SQL): only 0.5 is free
        await env.Ledger.ExecuteAsync("UPDATE positions SET committed_quantity = 150000000 WHERE account_id = @a", ("a", env.Alice));
        var snapshot = await env.SnapshotAsync();
        var committed = await env.SellAsync(env.Alice, "0.50000001");
        Assert.Equal(422, committed.Status);
        Assert.Equal("urn:pptrade:problem:insufficient-position", Problem(committed));
        Assert.Equal(snapshot, await env.SnapshotAsync());
        Assert.Equal(201, (await env.SellAsync(env.Alice, "0.50000000")).Status);
    }

    [Fact]
    public async Task Symbols_and_prices_are_checked_before_any_money_moves()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");

        var unknown = await env.PlaceAsync(env.Alice, env.Body("buy", "1.00000000", "NOPE"));
        Assert.Equal(422, unknown.Status);
        Assert.Equal("urn:pptrade:problem:unknown-symbol", Problem(unknown));

        env.MarketData.Set("OFFLINE", "disabled");
        var disabled = await env.PlaceAsync(env.Alice, env.Body("buy", "1.00000000", "OFFLINE"));
        Assert.Equal(422, disabled.Status);
        Assert.Equal("urn:pptrade:problem:instrument-disabled", Problem(disabled));

        env.MarketData.Set("NOPRICE");
        var noPrice = await env.PlaceAsync(env.Alice, env.Body("buy", "1.00000000", "NOPRICE"));
        Assert.Equal(422, noPrice.Status);
        Assert.Equal("urn:pptrade:problem:no-price", Problem(noPrice));

        foreach (var bad in new[] { "abc", "0.00000000", "-1.00000000", "100", "100.0", "1e5" })
        {
            await env.SetRawPriceAsync(bad);
            var malformed = await env.BuyAsync(env.Alice, "1.00000000");
            Assert.Equal(422, malformed.Status);
            Assert.Equal("urn:pptrade:problem:no-price", Problem(malformed));
        }

        Assert.Equal(0, await env.CountAsync("orders"));
        Assert.Equal(0, await env.CountAsync("outbox"));
        Assert.Equal(0, await env.CountAsync("idempotency_keys"));
    }

    [Fact]
    public async Task A_dependency_that_is_down_fails_closed_with_the_plain_500_and_stores_nothing()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "1.00000000")).Status); // the account exists
        var before = await env.SnapshotAsync();

        env.MarketData.Down = true;
        env.Ledger.Time.Advance(TimeSpan.FromMinutes(5)); // past any cached instrument
        var down = await env.BuyAsync(env.Alice, "1.00000000");
        Assert.Equal(500, down.Status);
        Assert.Equal("urn:pptrade:problem:internal", Problem(down));
        Assert.DoesNotContain("market-data", down.Raw);
        Assert.Equal(before, await env.SnapshotAsync());

        env.MarketData.Down = false;
        env.MarketData.SetRaw(env.Symbol, HttpStatusCode.InternalServerError, "oops");
        Assert.Equal(500, (await env.BuyAsync(env.Alice, "1.00000000")).Status);
        env.MarketData.SetRaw(env.Symbol, HttpStatusCode.OK, "not json");
        Assert.Equal(500, (await env.BuyAsync(env.Alice, "1.00000000")).Status);
        env.MarketData.SetRaw(env.Symbol, HttpStatusCode.OK, "{\"status\":\"weird\"}");
        Assert.Equal(500, (await env.BuyAsync(env.Alice, "1.00000000")).Status);
        Assert.Equal(before, await env.SnapshotAsync());

        // the failures were not cached: once it answers again the order goes through
        env.MarketData.Set(env.Symbol);
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "1.00000000")).Status);
    }

    [Fact]
    public async Task A_slow_market_data_api_is_cut_off_and_fails_closed()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        env.MarketData.Delay = TimeSpan.FromSeconds(30);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var reply = await env.BuyAsync(env.Alice, "1.00000000");
        Assert.Equal(500, reply.Status);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "the call must time out after about 2 seconds");
        Assert.Equal(0, await env.CountAsync("orders"));
    }

    [Fact]
    public async Task Valkey_down_fails_closed_with_the_plain_500()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey, redisOverride: "127.0.0.1:1,connectTimeout=500,abortConnect=false,syncTimeout=500,asyncTimeout=500");
        var reply = await env.BuyAsync(env.Alice, "1.00000000");
        Assert.Equal(500, reply.Status);
        Assert.Equal("urn:pptrade:problem:internal", Problem(reply));
        Assert.Equal(0, await env.CountAsync("orders"));
        Assert.Equal(0, await env.CountAsync("idempotency_keys"));
        string all;
        lock (env.Ledger.Logs.Lines) all = string.Join("\n", env.Ledger.Logs.Lines);
        Assert.DoesNotContain("127.0.0.1:1", all); // no address with a possible credential reaches a log
    }

    [Fact]
    public async Task The_instrument_answer_is_cached_and_a_changed_status_shows_after_the_cache_expires()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "1.00000000")).Status);
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "1.00000000")).Status);
        Assert.Equal(1, env.MarketData.Calls(env.Symbol));
        env.MarketData.Set(env.Symbol, "disabled");
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "1.00000000")).Status); // still the cached answer
        env.Ledger.Time.Advance(TimeSpan.FromSeconds(61));
        var after = await env.BuyAsync(env.Alice, "1.00000000");
        Assert.Equal(422, after.Status);
        Assert.Equal("urn:pptrade:problem:instrument-disabled", Problem(after));
        Assert.Equal(2, env.MarketData.Calls(env.Symbol));
    }

    // ---------------------------------------------------------------- request shape

    [Theory]
    [InlineData("{\"type\":\"market\",\"symbol\":\"BTCUSDT\",\"side\":\"buy\"}")]
    [InlineData("{\"type\":\"market\",\"symbol\":\"BTCUSDT\",\"side\":\"buy\",\"quantity\":\"1.0\"}")]
    [InlineData("{\"type\":\"market\",\"symbol\":\"BTCUSDT\",\"side\":\"buy\",\"quantity\":\"0.00000000\"}")]
    [InlineData("{\"type\":\"market\",\"symbol\":\"BTCUSDT\",\"side\":\"buy\",\"quantity\":1}")]
    [InlineData("{\"type\":\"market\",\"symbol\":\"BTCUSDT\",\"side\":\"hold\",\"quantity\":\"1.00000000\"}")]
    [InlineData("{\"type\":\"market\",\"symbol\":\"btcusdt\",\"side\":\"buy\",\"quantity\":\"1.00000000\"}")]
    [InlineData("{\"type\":\"market\",\"symbol\":\"BTCUSDT\",\"side\":\"buy\",\"quantity\":\"1.00000000\",\"accountId\":\"00000000-0000-0000-0000-000000000001\"}")]
    [InlineData("{\"type\":\"market\",\"symbol\":\"BTCUSDT\",\"side\":\"buy\",\"quantity\":\"1.00000000\",\"limitPrice\":\"1.00000000\"}")]
    [InlineData("{\"type\":\"stop\",\"symbol\":\"BTCUSDT\",\"side\":\"buy\",\"quantity\":\"1.00000000\"}")]
    [InlineData("{\"type\":\"limit\",\"symbol\":\"BTCUSDT\",\"side\":\"buy\",\"quantity\":\"1.00000000\",\"limitPrice\":\"1.00000000\"}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{not json")]
    [InlineData("")]
    public async Task A_bad_body_is_a_400_validation_problem_and_stores_nothing(string body)
    {
        await using var env = await NewAsync();
        var reply = await env.PlaceAsync(env.Alice, body);
        Assert.Equal(400, reply.Status);
        Assert.Equal("urn:pptrade:problem:validation", Problem(reply));
        Assert.Equal(0, await env.CountAsync("orders"));
        Assert.Equal(0, await env.CountAsync("idempotency_keys"));
        Assert.Equal(0, await env.CountAsync("accounts"));
    }

    [Fact]
    public async Task The_idempotency_key_header_is_required_and_checked()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        Assert.Equal(400, (await env.PlaceAsync(env.Alice, env.Body("buy", "1.00000000"), noKey: true)).Status);
        Assert.Equal(400, (await env.PlaceAsync(env.Alice, env.Body("buy", "1.00000000"), key: "short")).Status);
        Assert.Equal(0, await env.CountAsync("orders"));
    }

    [Fact]
    public async Task A_body_that_is_too_large_is_refused()
    {
        await using var env = await NewAsync();
        var huge = "{\"type\":\"market\",\"symbol\":\"BTCUSDT\",\"side\":\"buy\",\"quantity\":\"1.00000000\",\"pad\":\"" + new string('x', 100_000) + "\"}";
        var reply = await env.PlaceAsync(env.Alice, huge);
        Assert.Equal(400, reply.Status);
    }

    // ---------------------------------------------------------------- slippage

    [Theory]
    [InlineData("0", 0)]
    [InlineData("25", 25)]
    [InlineData("9999", 9999)]
    public async Task Slippage_comes_from_the_setting(string setting, int bps)
    {
        await using var env = await NewAsync(setting);
        await env.SetPriceAsync("1000.00000000");
        var buy = await env.BuyAsync(env.Alice, "1.00000000");
        Assert.Equal(201, buy.Status);
        Assert.Equal(bps, buy.Body.GetProperty("fill").GetProperty("slippageBps").GetInt32());
        Assert.Equal(OrderEnv.ExpectedExecPrice(OrderEnv.Units("1000.00000000"), bps, true) / 100_000_000m,
            decimal.Parse(buy.Body.GetProperty("fill").GetProperty("price").GetString()!, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task A_buy_is_priced_above_and_a_sell_below_the_latest_price_by_default()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("1000.00000000");
        var buy = await env.BuyAsync(env.Alice, "1.00000000");
        var sell = await env.SellAsync(env.Alice, "1.00000000");
        Assert.Equal("1000.50000000", buy.Body.GetProperty("fill").GetProperty("price").GetString());
        Assert.Equal("999.50000000", sell.Body.GetProperty("fill").GetProperty("price").GetString());
    }

    [Theory]
    [InlineData("10000")]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("1.5")]
    public async Task A_bad_slippage_setting_stops_the_service_at_start_and_names_the_variable_only(string value)
    {
        var dll = Path.Combine(AppContext.BaseDirectory, "Ledger.Api.dll");
        var info = new System.Diagnostics.ProcessStartInfo("dotnet", $"\"{dll}\"") { RedirectStandardError = true, RedirectStandardOutput = true };
        info.Environment["LEDGER_DB_CONNECTION"] = "Host=127.0.0.1;Port=1;Database=x;Username=secretuser;Password=secretpass";
        info.Environment["LEDGER_SLIPPAGE_BPS"] = value;
        info.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        using var process = System.Diagnostics.Process.Start(info)!;
        var errors = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(2, process.ExitCode);
        Assert.Contains("LEDGER_SLIPPAGE_BPS", errors);
        Assert.DoesNotContain("secretpass", errors);
    }

    // ---------------------------------------------------------------- auth

    [Fact]
    public async Task No_token_is_401_and_a_token_without_orders_write_is_403_and_neither_writes()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        var none = await env.PlaceAsync(env.Alice, env.Body("buy", "1.00000000"), token: "nope");
        Assert.Equal(401, none.Status);
        var readOnly = await env.PlaceAsync(env.Alice, env.Body("buy", "1.00000000"), token: env.Token(env.Alice, "orders:read"));
        Assert.Equal(403, readOnly.Status);
        Assert.Equal("urn:pptrade:problem:forbidden", Problem(readOnly));
        var noPerms = await env.PlaceAsync(env.Alice, env.Body("buy", "1.00000000"), token: Ledger.Tests.Accounts.Tokens.Mint(env.Ledger.Key, env.Alice, env.Ledger.Time.GetUtcNow(), perms: []));
        Assert.Equal(403, noPerms.Status);
        Assert.Equal(0, await env.CountAsync("orders"));
        Assert.Equal(0, await env.CountAsync("accounts"));
        Assert.Equal(0, await env.CountAsync("idempotency_keys"));
    }

    [Fact]
    public async Task A_role_name_in_the_token_does_not_grant_the_permission()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        var reply = await env.PlaceAsync(env.Alice, env.Body("buy", "1.00000000"), token: env.Token(env.Alice, "trader", "admin", "orders:writes"));
        Assert.Equal(403, reply.Status);
    }

    [Fact]
    public async Task Two_users_are_independent_and_one_cannot_reach_the_others_account()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        var key = OrderEnv.NewKey();
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "1.00000000", key)).Status);
        var bob = await env.BuyAsync(env.Bob, "1.00000000", key); // the same key is another request for another user
        Assert.Equal(201, bob.Status);
        Assert.Null(bob.Headers.Contains("Idempotent-Replayed") ? "replayed" : null);
        Assert.Equal(2, await env.CountAsync("orders"));
        Assert.Equal(1, await env.CountAsync("orders", env.Alice));
        Assert.Equal(1, await env.CountAsync("orders", env.Bob));
        // Bob has nothing to sell that is Alice's
        Assert.Equal(201, (await env.SellAsync(env.Bob, "1.00000000")).Status);
        Assert.Equal(422, (await env.SellAsync(env.Bob, "0.00000001")).Status);
        Assert.Equal((100_000_000L, 100_050_000L, 0L).Item1, (await env.PositionAsync(env.Alice)).Quantity);
    }

    // ---------------------------------------------------------------- idempotency through the endpoint

    [Fact]
    public async Task The_same_key_and_body_twice_is_one_order_and_a_200_replay_of_the_same_body()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        var key = OrderEnv.NewKey();
        var first = await env.BuyAsync(env.Alice, "1.00000000", key);
        await env.SetPriceAsync("200.00000000", seq: 2); // the price moved: a replay must not reprice
        var second = await env.BuyAsync(env.Alice, "1.00000000", key);
        Assert.Equal(201, first.Status);
        Assert.Equal(200, second.Status);
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(JsonSerializer.Serialize(JsonSerializer.Deserialize<JsonElement>(first.Raw)), JsonSerializer.Serialize(JsonSerializer.Deserialize<JsonElement>(second.Raw)));
        Assert.Equal(1, await env.CountAsync("orders"));
        Assert.Equal(1, await env.CountAsync("fills"));
        Assert.Equal(1, await env.CountAsync("ledger_entries", env.Alice) - 1); // minus the deposit
        Assert.Equal(1, await env.CountAsync("outbox"));
        Assert.Equal(1, await env.CountAsync("idempotency_keys"));
    }

    [Fact]
    public async Task The_same_key_with_another_body_is_422_key_reused_and_changes_nothing()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        var key = OrderEnv.NewKey();
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "1.00000000", key)).Status);
        var before = await env.SnapshotAsync();
        var other = await env.BuyAsync(env.Alice, "2.00000000", key);
        Assert.Equal(422, other.Status);
        Assert.Equal("urn:pptrade:problem:idempotency-key-reused", Problem(other));
        var flipped = await env.SellAsync(env.Alice, "1.00000000", key);
        Assert.Equal("urn:pptrade:problem:idempotency-key-reused", Problem(flipped));
        Assert.Equal(before, await env.SnapshotAsync());
    }

    [Fact]
    public async Task Property_order_and_layout_do_not_make_a_different_request()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        var key = OrderEnv.NewKey();
        var a = "{\"type\":\"market\",\"symbol\":\"" + env.Symbol + "\",\"side\":\"buy\",\"quantity\":\"1.00000000\"}";
        var b = "{ \"quantity\": \"1.00000000\", \"side\": \"buy\", \"symbol\": \"" + env.Symbol + "\", \"type\": \"market\" }";
        Assert.Equal(201, (await env.PlaceAsync(env.Alice, a, key)).Status);
        Assert.Equal(200, (await env.PlaceAsync(env.Alice, b, key)).Status);
        Assert.Equal(1, await env.CountAsync("orders"));
    }

    [Fact]
    public async Task Twenty_five_parallel_identical_requests_make_exactly_one_order()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "0.00000001")).Status); // the account exists, so the race is on the key, not on account creation
        var key = OrderEnv.NewKey();
        var replies = await Task.WhenAll(Enumerable.Range(0, 25).Select(_ => env.BuyAsync(env.Alice, "1.00000000", key)));
        Assert.Equal(1, replies.Count(r => r.Status == 201));
        Assert.All(replies.Where(r => r.Status != 201), r => Assert.True(r.Status is 200 or 409, r.Raw));
        Assert.Equal(2, await env.CountAsync("orders")); // the first small one and the raced one
        Assert.Equal(2, await env.CountAsync("fills"));
        Assert.Equal(2, await env.CountAsync("outbox"));
    }

    [Fact]
    public async Task First_ever_orders_in_parallel_from_a_new_user_create_one_account_with_one_deposit()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("10.00000000");
        var replies = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => env.BuyAsync(env.Alice, "1.00000000")));
        Assert.All(replies, r => Assert.Equal(201, r.Status));
        Assert.Equal(1, await env.CountAsync("accounts"));
        Assert.Equal(1, await env.Ledger.ScalarAsync<long>("SELECT count(*) FROM ledger_entries WHERE kind = 'initial_deposit'"));
        Assert.Equal(20, await env.CountAsync("orders"));
    }

    [Fact]
    public async Task A_first_order_creates_the_account_and_get_account_agrees()
    {
        await using var env = await NewAsync("0");
        await env.SetPriceAsync("100.00000000");
        Assert.Equal(0, await env.CountAsync("accounts"));
        var reply = await env.BuyAsync(env.Alice, "1.00000000");
        Assert.Equal(201, reply.Status);
        var account = await env.Ledger.SendAsync(HttpMethod.Get, "/account", env.Token(env.Alice, "orders:read"));
        Assert.Equal(200, account.Status);
        Assert.Equal("99900.000000", account.Body.GetProperty("cash").GetString());
        Assert.Equal("100.000000", account.Body.GetProperty("positionsValue").GetString());
        Assert.Equal("100000.000000", account.Body.GetProperty("equity").GetString());
        Assert.Equal(1, await env.Ledger.ScalarAsync<long>("SELECT count(*) FROM ledger_entries WHERE kind = 'initial_deposit' AND amount_micro = 100000000000"));
    }

    // ---------------------------------------------------------------- the race for the cash

    [Fact]
    public async Task Thirty_parallel_buys_never_spend_more_than_the_cash()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("10000.00000000");
        Assert.Equal(200, (await env.Ledger.GetAccountAsync(env.Ledger.TokenFor(env.Alice))).Status); // the account exists
        // each costs 10005.00000000 x 2 = 20010 USD: four fit in 100000 USD, the fifth does not
        var replies = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => env.BuyAsync(env.Alice, "2.00000000")));
        Assert.Equal(4, replies.Count(r => r.Status == 201));
        Assert.Equal(26, replies.Count(r => r.Status == 422 && Problem(r) == "urn:pptrade:problem:insufficient-cash"));
        Assert.Equal(100_000_000_000 - 4 * 20_010_000_000, await env.CashAsync(env.Alice));
        Assert.Equal(4, await env.CountAsync("orders"));
        Assert.Equal(4, await env.CountAsync("fills"));
        Assert.Equal(4, await env.CountAsync("outbox"));
    }

    [Fact]
    public async Task Thirty_parallel_sells_never_sell_shares_that_are_not_owned()
    {
        await using var env = await NewAsync("0");
        await env.SetPriceAsync("10.00000000");
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "10.00000000")).Status);
        var replies = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => env.SellAsync(env.Alice, "1.00000000")));
        Assert.Equal(10, replies.Count(r => r.Status == 201));
        Assert.Equal(20, replies.Count(r => r.Status == 422 && Problem(r) == "urn:pptrade:problem:insufficient-position"));
        Assert.Equal((0L, 0L, 0L), await env.PositionAsync(env.Alice));
        Assert.Equal(100_000_000_000, await env.CashAsync(env.Alice));
    }

    [Fact]
    public async Task Parallel_buys_and_sells_by_one_account_keep_every_invariant()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("50.00000000");
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "100.00000000")).Status);
        var tasks = Enumerable.Range(0, 40).Select(i => i % 2 == 0 ? env.BuyAsync(env.Alice, "7.00000000") : env.SellAsync(env.Alice, "9.00000000"));
        var replies = await Task.WhenAll(tasks);
        Assert.All(replies, r => Assert.True(r.Status is 201 or 422, r.Raw));
        await AssertInvariantsAsync(env);
    }

    // ---------------------------------------------------------------- all or nothing

    [Theory]
    [InlineData("orders", "INSERT")]
    [InlineData("fills", "INSERT")]
    [InlineData("ledger_entries", "INSERT")]
    [InlineData("accounts", "UPDATE")]
    [InlineData("positions", "INSERT OR UPDATE")]
    [InlineData("outbox", "INSERT")]
    public async Task A_failure_after_any_write_step_leaves_none_of_the_writes_and_no_key(string table, string when)
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "1.00000000")).Status); // the account and a position exist
        var before = await env.SnapshotAsync();
        var position = await env.PositionAsync(env.Alice);
        await env.Ledger.ExecuteAsync($"""
            CREATE FUNCTION boom() RETURNS trigger AS $$ BEGIN RAISE EXCEPTION 'injected failure'; END $$ LANGUAGE plpgsql;
            CREATE TRIGGER boom_trigger BEFORE {when} ON {table} FOR EACH ROW EXECUTE FUNCTION boom();
            """);
        var key = OrderEnv.NewKey();
        var failed = await env.BuyAsync(env.Alice, "1.00000000", key);
        Assert.Equal(500, failed.Status);
        Assert.Equal("urn:pptrade:problem:internal", Problem(failed));
        Assert.DoesNotContain("injected", failed.Raw);
        await env.Ledger.ExecuteAsync($"DROP TRIGGER boom_trigger ON {table}; DROP FUNCTION boom();");
        Assert.Equal(before, await env.SnapshotAsync());
        Assert.Equal(position, await env.PositionAsync(env.Alice));
        // the key was not stored: the same request now works
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "1.00000000", key)).Status);
    }

    [Fact]
    public async Task A_sell_failing_after_its_writes_leaves_the_position_and_cash_as_they_were()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "2.00000000")).Status);
        var before = await env.SnapshotAsync();
        var position = await env.PositionAsync(env.Alice);
        await env.Ledger.ExecuteAsync("""
            CREATE FUNCTION boom() RETURNS trigger AS $$ BEGIN RAISE EXCEPTION 'injected failure'; END $$ LANGUAGE plpgsql;
            CREATE TRIGGER boom_trigger BEFORE INSERT ON outbox FOR EACH ROW EXECUTE FUNCTION boom();
            """);
        Assert.Equal(500, (await env.SellAsync(env.Alice, "1.00000000")).Status);
        await env.Ledger.ExecuteAsync("DROP TRIGGER boom_trigger ON outbox; DROP FUNCTION boom();");
        Assert.Equal(before, await env.SnapshotAsync());
        Assert.Equal(position, await env.PositionAsync(env.Alice));
    }

    // ---------------------------------------------------------------- the event

    [Fact]
    public async Task The_outbox_row_is_a_valid_OrderFilled_event_keyed_by_the_account()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("65432.10987654");
        var reply = await env.BuyAsync(env.Alice, "0.12345678");
        Assert.Equal(201, reply.Status);
        var sell = await env.SellAsync(env.Alice, "0.02000000");
        Assert.Equal(201, sell.Status);

        await using var c = new NpgsqlConnection(env.Ledger.ConnectionString);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT id, topic, key, payload::text, published_at FROM outbox ORDER BY id", c);
        await using var r = await cmd.ExecuteReaderAsync();
        var ids = new List<long>();
        var eventIds = new HashSet<string>();
        while (await r.ReadAsync())
        {
            var id = r.GetInt64(0);
            ids.Add(id);
            Assert.Equal("order-events", r.GetString(1));
            Assert.Equal(env.Alice.ToString(), r.GetString(2));
            Assert.True(r.IsDBNull(4)); // nothing publishes inside the transaction
            var payload = JsonNode.Parse(r.GetString(3))!;
            Assert.True(OrderEnv.Valid(OrderEnv.EventSchema, payload), payload.ToJsonString());
            Assert.Equal("OrderFilled", payload["type"]!.GetValue<string>());
            Assert.Equal(1, payload["version"]!.GetValue<int>());
            Assert.Equal(id, payload["payload"]!["sequence"]!.GetValue<long>()); // the sequence is the outbox row id
            Assert.Equal(env.Alice.ToString(), payload["payload"]!["accountId"]!.GetValue<string>());
            Assert.Equal("market", payload["payload"]!["orderType"]!.GetValue<string>());
            Assert.True(eventIds.Add(payload["eventId"]!.GetValue<string>()));
        }
        Assert.Equal(2, ids.Count);
        Assert.True(ids[0] < ids[1]);
        var first = JsonNode.Parse(await env.Ledger.ScalarAsync<string>("SELECT payload::text FROM outbox ORDER BY id LIMIT 1"))!["payload"]!;
        Assert.Equal(reply.Body.GetProperty("id").GetString(), first["orderId"]!.GetValue<string>());
        Assert.Equal(reply.Body.GetProperty("fill").GetProperty("id").GetString(), first["fillId"]!.GetValue<string>());
        Assert.Equal(reply.Body.GetProperty("fill").GetProperty("price").GetString(), first["price"]!.GetValue<string>());
        Assert.Equal(reply.Body.GetProperty("fill").GetProperty("notional").GetString(), first["notional"]!.GetValue<string>());
    }


    // ---------------------------------------------------------------- found by the fresh-context review

    [Fact]
    public async Task A_finished_order_is_still_replayed_when_market_data_is_down_or_the_instrument_was_disabled_since()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        var key = OrderEnv.NewKey();
        var first = await env.BuyAsync(env.Alice, "1.00000000", key);
        Assert.Equal(201, first.Status);
        env.Ledger.Time.Advance(TimeSpan.FromMinutes(5)); // past the cached instrument

        env.MarketData.Set(env.Symbol, "disabled");
        var disabled = await env.BuyAsync(env.Alice, "1.00000000", key);
        Assert.Equal(200, disabled.Status);
        Assert.Equal("true", disabled.Headers.GetValues("Idempotent-Replayed").Single());

        env.Ledger.Time.Advance(TimeSpan.FromMinutes(5));
        env.MarketData.Down = true;
        var down = await env.BuyAsync(env.Alice, "1.00000000", key);
        Assert.Equal(200, down.Status);
        Assert.Equal(first.Body.GetProperty("id").GetString(), down.Body.GetProperty("id").GetString());
        Assert.Equal(1, await env.CountAsync("orders"));
    }

    [Fact]
    public async Task A_value_beyond_the_long_range_is_an_insufficient_cash_for_a_buy_and_insufficient_position_for_a_sell()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("90000000000.00000000");
        var buy = await env.BuyAsync(env.Alice, "90000000000.00000000");
        Assert.Equal(422, buy.Status);
        Assert.Equal("urn:pptrade:problem:insufficient-cash", Problem(buy));
        var sell = await env.SellAsync(env.Alice, "90000000000.00000000");
        Assert.Equal(422, sell.Status);
        Assert.Equal("urn:pptrade:problem:insufficient-position", Problem(sell));
        Assert.Equal(0, await env.CountAsync("orders"));
        Assert.Equal(0, await env.CountAsync("idempotency_keys"));
    }

    [Fact]
    public async Task The_times_in_the_answer_are_the_stored_times()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        env.Ledger.Time.Advance(TimeSpan.FromTicks(1_234_567)); // a fraction of a second
        var reply = await env.BuyAsync(env.Alice, "1.00000000");
        Assert.Equal(201, reply.Status);
        var stored = await env.Ledger.ScalarAsync<string>("""SELECT to_char(created_at AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US"Z"') FROM orders""");
        Assert.Equal(reply.Body.GetProperty("createdAt").GetString()!.Replace("Z", ".000000Z"), stored);
        var filled = await env.Ledger.ScalarAsync<string>("""SELECT to_char(filled_at AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US"Z"') FROM fills""");
        Assert.Equal(reply.Body.GetProperty("fill").GetProperty("filledAt").GetString()!.Replace("Z", ".000000Z"), filled);
    }

    [Fact]
    public async Task Selling_a_position_in_pieces_removes_exactly_its_cost_basis_in_total()
    {
        await using var env = await NewAsync("0");
        await env.SetPriceAsync("3.33333333");
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "7.00000000")).Status);
        var (_, basis, _) = await env.PositionAsync(env.Alice);
        var removed = 0L;
        for (var i = 0; i < 7; i++)
        {
            var (_, before, _) = await env.PositionAsync(env.Alice);
            Assert.Equal(201, (await env.SellAsync(env.Alice, "1.00000000")).Status);
            var (q, after, _) = await env.PositionAsync(env.Alice);
            removed += before - after;
            Assert.True(after >= 0);
            Assert.True(q > 0 || after == 0);
        }
        Assert.Equal(basis, removed);
        Assert.Equal((0L, 0L), ((await env.PositionAsync(env.Alice)).Quantity, (await env.PositionAsync(env.Alice)).Cost));
        await AssertInvariantsAsync(env);
    }

    [Fact]
    public async Task Parallel_orders_of_different_accounts_do_not_wait_for_each_other()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        var users = Enumerable.Range(0, 12).Select(_ => Guid.NewGuid()).ToArray();
        var replies = await Task.WhenAll(users.SelectMany(u => new[] { env.BuyAsync(u, "1.00000000"), env.BuyAsync(u, "2.00000000") }));
        Assert.All(replies, r => Assert.Equal(201, r.Status));
        Assert.Equal(24, await env.CountAsync("orders"));
        await AssertInvariantsAsync(env);
    }

    // ---------------------------------------------------------------- invariants over a mixed run

    [Fact]
    public async Task After_a_random_run_cash_equals_the_ledger_and_positions_equal_the_fills()
    {
        await using var env = await NewAsync();
        var random = new Random(20261204);
        var users = new[] { env.Alice, env.Bob, Guid.NewGuid() };
        var seq = 1L;
        for (var i = 0; i < 60; i++)
        {
            var price = random.Next(1, 90_000) + "." + random.Next(0, 99_999_999).ToString("D8");
            await env.SetPriceAsync(price, seq: ++seq);
            var user = users[random.Next(users.Length)];
            var quantity = (random.Next(0, 3) == 0 ? random.Next(0, 5) : 0) + "." + random.Next(1, 99_999_999).ToString("D8");
            var reply = random.Next(0, 5) < 3 ? await env.BuyAsync(user, quantity) : await env.SellAsync(user, quantity);
            Assert.True(reply.Status is 201 or 422 or 400, reply.Raw);
        }
        await AssertInvariantsAsync(env);
        Assert.True(await env.CountAsync("fills") > 10);
    }

    private static async Task AssertInvariantsAsync(OrderEnv env)
    {
        // cash equals the sum of the ledger entries, per account, and never below zero
        Assert.Equal(0, await env.Ledger.ScalarAsync<long>("""
            SELECT count(*) FROM accounts a WHERE a.cash_micro <> (SELECT coalesce(sum(amount_micro), 0) FROM ledger_entries e WHERE e.account_id = a.id) OR a.cash_micro < 0
            """));
        // a position equals its buys minus its sells, and its cost basis is never negative
        Assert.Equal(0, await env.Ledger.ScalarAsync<long>("""
            SELECT count(*) FROM positions p WHERE p.quantity <> coalesce((SELECT sum(CASE f.side WHEN 'buy' THEN f.quantity ELSE -f.quantity END) FROM fills f WHERE f.account_id = p.account_id AND f.symbol = p.symbol), 0)
            """));
        // at most one fill per order, every order filled, every fill with its entry and its event
        Assert.Equal(0, await env.Ledger.ScalarAsync<long>("SELECT count(*) FROM (SELECT order_id FROM fills GROUP BY order_id HAVING count(*) > 1) x"));
        Assert.Equal(await env.CountAsync("orders"), await env.CountAsync("fills"));
        Assert.Equal(await env.CountAsync("fills"), await env.Ledger.ScalarAsync<long>("SELECT count(*) FROM ledger_entries WHERE kind <> 'initial_deposit'"));
        Assert.Equal(await env.CountAsync("fills"), await env.CountAsync("outbox"));
        Assert.Equal(0, await env.Ledger.ScalarAsync<long>("SELECT count(*) FROM outbox WHERE (payload->'payload'->>'sequence')::bigint <> id"));
        // realized profit plus cost basis is what the sells and buys say: sum(sell notional) - sum(buy notional) + cost basis = realized, per position
        Assert.Equal(0, await env.Ledger.ScalarAsync<long>("""
            SELECT count(*) FROM positions p WHERE
              coalesce((SELECT sum(CASE f.side WHEN 'sell' THEN f.notional_micro ELSE -f.notional_micro END) FROM fills f WHERE f.account_id = p.account_id AND f.symbol = p.symbol), 0)
              + p.cost_basis_micro <> p.realized_pnl_micro
            """));
    }
}
