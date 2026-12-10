using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using Ledger.Tests.Accounts;
using Ledger.Tests.Orders;
using Ledger.Tests.Persistence;

namespace Ledger.Tests.Portfolio;

/// <summary>
/// E8.2: GET /positions. Average cost = cost basis / quantity rounded UP (D1); market value = price x quantity rounded DOWN (like a sale, ADR-010);
/// unrealized P&L = market value - cost basis (D2); null price fields without a usable price. Every expected value is worked out by hand in the
/// comments (and was checked with Python integers when the tests were written).
/// </summary>
[Collection(OrdersCollection.Name)]
public class PositionsTests(PostgresFixture pg, ValkeyFixture valkey)
{
    private static readonly JsonSchema ListSchema = ContractFiles.Schema("contracts/openapi/ledger.yaml", "PositionList");
    private const string Unreachable = "127.0.0.1:1,connectTimeout=500,abortConnect=false,syncTimeout=500,asyncTimeout=500";

    // ---------------------------------------------------------------- helpers

    private static string NewStem() => "S" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();

    private static Task<Reply> ListAsync(OrderEnv env, Guid user) => env.Ledger.SendAsync(HttpMethod.Get, "/positions", env.Ledger.TokenFor(user));

    private static async Task OpenAsync(OrderEnv env, Guid user) => Assert.Equal(200, (await env.Ledger.GetAccountAsync(env.Ledger.TokenFor(user))).Status);

    private static Task PositionAsync(OrderEnv env, Guid user, string symbol, long quantity, long cost, long committed = 0) => env.Ledger.ExecuteAsync(
        "INSERT INTO positions (account_id, symbol, quantity, committed_quantity, cost_basis_micro, realized_pnl_micro) VALUES (@a, @s, @q, @c, @b, 0)",
        ("a", user), ("s", symbol), ("q", quantity), ("c", committed), ("b", cost));

    /// <summary>The list, checked against the contract's PositionList.</summary>
    private static async Task<List<JsonElement>> ItemsAsync(OrderEnv env, Guid user)
    {
        var r = await ListAsync(env, user);
        Assert.Equal(200, r.Status);
        Assert.True(OrderEnv.Valid(ListSchema, JsonNode.Parse(r.Raw)!), r.Raw);
        Assert.Equal("2026-01-02T12:00:00Z", r.Body.GetProperty("asOf").GetString()); // the injected clock
        return r.Body.GetProperty("items").EnumerateArray().ToList();
    }

    private static string? Text(JsonElement item, string name) => item.GetProperty(name).ValueKind == JsonValueKind.Null ? null : item.GetProperty(name).GetString();

    private static void AssertItem(JsonElement item, string symbol, string quantity, string reserved, string available, string averageCost, string? price, string? value, string? pnl)
    {
        Assert.Equal(symbol, Text(item, "symbol"));
        Assert.Equal(quantity, Text(item, "quantity"));
        Assert.Equal(reserved, Text(item, "reservedQuantity"));
        Assert.Equal(available, Text(item, "availableQuantity"));
        Assert.Equal(averageCost, Text(item, "averageCost"));
        Assert.Equal(price, Text(item, "marketPrice"));
        Assert.Equal(value, Text(item, "marketValue"));
        Assert.Equal(pnl, Text(item, "unrealizedPnl"));
    }

    private static async Task<long> PriceReadsOfOneListAsync(OrderEnv env, Guid user)
    {
        var before = await env.ValkeyHgetsAsync();
        Assert.Equal(200, (await ListAsync(env, user)).Status);
        return await env.ValkeyHgetsAsync() - before;
    }

    private static long Micro(string text) => text.StartsWith('-') ? -OrderEnv.Units(text[1..]) : OrderEnv.Units(text);

    // ---------------------------------------------------------------- check 2: the contract's example

    [Fact]
    public async Task The_contract_example_comes_out_with_the_average_rounded_up()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey);
        await OpenAsync(env, env.Alice);
        // 0.12345678 shares that cost 8083.692221:
        //   average = 8083.692221 / 0.12345678 = 65477.912359288…, rounded up 65477.91235929 (down would be …928; the contract example's …5346 is off)
        //   value   = 65432.10987654 x 0.12345678 = 8078.0375939638…, rounded down 8078.037593 (up would be …594)
        //   P&L     = 8078.037593 - 8083.692221 = -5.654628
        await PositionAsync(env, env.Alice, env.Symbol, quantity: 12_345_678, cost: 8_083_692_221);
        await env.SetPriceAsync("65432.10987654");
        var items = await ItemsAsync(env, env.Alice);
        AssertItem(Assert.Single(items), env.Symbol, "0.12345678", "0.00000000", "0.12345678", "65477.91235929", "65432.10987654", "8078.037593", "-5.654628");
    }

    // ---------------------------------------------------------------- check 3: a hand-computed set, sorted by symbol

    [Fact]
    public async Task A_hand_computed_set_with_profit_loss_and_an_exact_average_sorted_by_symbol()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey);
        var stem = NewStem();
        await OpenAsync(env, env.Alice);
        // inserted out of order: the answer is sorted by symbol
        // D: 987.65432109 that cost 123456.789012, price 125: average 124.999998866…, up 124.99999887; value 123456.790136 (rounded down from
        //    123456.79013625); P&L 123456.790136 - 123456.789012 = 0.001124 (average x quantity would give 0.001116: P&L uses the cost basis)
        await PositionAsync(env, env.Alice, stem + "D", quantity: 98_765_432_109, cost: 123_456_789_012);
        await env.SetPriceAsync("125.00000000", stem + "D");
        // C: 2 that cost 250.000000, price 100: average exactly 125.00000000; value 200.000000; P&L -50.000000
        await PositionAsync(env, env.Alice, stem + "C", quantity: 200_000_000, cost: 250_000_000);
        await env.SetPriceAsync("100.00000000", stem + "C");
        // A: 3 that cost 300.000000, price 123.45678901: average exactly 100.00000000; value 370.37036703 rounded down 370.370367; P&L 70.370367
        await PositionAsync(env, env.Alice, stem + "A", quantity: 300_000_000, cost: 300_000_000);
        await env.SetPriceAsync("123.45678901", stem + "A");
        // B: 0.33333333 that cost 100.000000, price 250.00000001: average 300.000003000…03, up 300.00000301 (down …300);
        //    value 83.33333250333… rounded down 83.333332 (up …333); P&L 83.333332 - 100 = -16.666668
        await PositionAsync(env, env.Alice, stem + "B", quantity: 33_333_333, cost: 100_000_000);
        await env.SetPriceAsync("250.00000001", stem + "B");

        // E: 500.00000003 that cost 1000.000001, price 2.5: average 2.000000006…, up 2.00000001 (down 2.00000000); value 1250.000000075 rounded
        //    down 1250.000000 (up …001); P&L 249.999999 (average x quantity would be 1000.000005 rounded down or …006 up: P&L uses the cost basis)
        await PositionAsync(env, env.Alice, stem + "E", quantity: 50_000_000_003, cost: 1_000_000_001);
        await env.SetPriceAsync("2.50000000", stem + "E");

        var items = await ItemsAsync(env, env.Alice);
        Assert.Equal(5, items.Count);
        AssertItem(items[0], stem + "A", "3.00000000", "0.00000000", "3.00000000", "100.00000000", "123.45678901", "370.370367", "70.370367");
        AssertItem(items[1], stem + "B", "0.33333333", "0.00000000", "0.33333333", "300.00000301", "250.00000001", "83.333332", "-16.666668");
        AssertItem(items[2], stem + "C", "2.00000000", "0.00000000", "2.00000000", "125.00000000", "100.00000000", "200.000000", "-50.000000");
        AssertItem(items[3], stem + "D", "987.65432109", "0.00000000", "987.65432109", "124.99999887", "125.00000000", "123456.790136", "0.001124");
        AssertItem(items[4], stem + "E", "500.00000003", "0.00000000", "500.00000003", "2.00000001", "2.50000000", "1250.000000", "249.999999");
    }

    // ---------------------------------------------------------------- check 4: after real orders

    [Fact]
    public async Task After_two_buys_and_a_partial_sell_the_numbers_follow_the_fills()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey, slippage: "0");
        // buy 1 at 100 (cost 100.000000), buy 0.3 at 130 (cost 39.000000): 1.3 that cost 139.000000
        await env.SetPriceAsync("100.00000000");
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "1.00000000")).Status);
        await env.SetPriceAsync("130.00000000");
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "0.30000000")).Status);
        // sell 0.7 at 150: E6.5 removes 139 x 0.7 / 1.3 = 74.846153846… rounded up 74.846154 of cost; left 0.6 that cost 64.153846
        await env.SetPriceAsync("150.00000000");
        Assert.Equal(201, (await env.SellAsync(env.Alice, "0.70000000")).Status);
        // now at 140: average 64.153846 / 0.6 = 106.9230766666…, up 106.92307667; value 84.000000; P&L 84 - 64.153846 = 19.846154
        await env.SetPriceAsync("140.00000000");
        var items = await ItemsAsync(env, env.Alice);
        AssertItem(Assert.Single(items), env.Symbol, "0.60000000", "0.00000000", "0.60000000", "106.92307667", "140.00000000", "84.000000", "19.846154");
    }

    // ---------------------------------------------------------------- check 5: no usable price means null price fields

    [Theory]
    [InlineData(null)]
    [InlineData("0.00000000")]
    [InlineData("12.5")]
    [InlineData("abc")]
    public async Task Without_a_usable_price_the_price_fields_are_null(string? raw)
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey);
        await OpenAsync(env, env.Alice);
        await PositionAsync(env, env.Alice, env.Symbol, quantity: 200_000_000, cost: 250_000_000); // average 125
        if (raw is not null) await env.SetRawPriceAsync(raw);
        var items = await ItemsAsync(env, env.Alice);
        AssertItem(Assert.Single(items), env.Symbol, "2.00000000", "0.00000000", "2.00000000", "125.00000000", null, null, null);
    }

    // ---------------------------------------------------------------- check 6: committed shares

    [Fact]
    public async Task Committed_shares_are_reserved_but_still_valued()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey);
        await OpenAsync(env, env.Alice);
        // 2 held, 1.5 committed to open limit sells: available 0.5; value on all 2 at 100 = 200.000000; P&L 200 - 250 = -50.000000
        await PositionAsync(env, env.Alice, env.Symbol, quantity: 200_000_000, cost: 250_000_000, committed: 150_000_000);
        await env.SetPriceAsync("100.00000000");
        var items = await ItemsAsync(env, env.Alice);
        AssertItem(Assert.Single(items), env.Symbol, "2.00000000", "1.50000000", "0.50000000", "125.00000000", "100.00000000", "200.000000", "-50.000000");
    }

    [Fact]
    public async Task All_shares_committed_leaves_none_available()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey);
        await OpenAsync(env, env.Alice);
        await PositionAsync(env, env.Alice, env.Symbol, quantity: 200_000_000, cost: 250_000_000, committed: 200_000_000);
        await env.SetPriceAsync("100.00000000");
        var items = await ItemsAsync(env, env.Alice);
        AssertItem(Assert.Single(items), env.Symbol, "2.00000000", "2.00000000", "0.00000000", "125.00000000", "100.00000000", "200.000000", "-50.000000");
    }

    [Fact]
    public async Task Shares_that_cost_nothing_have_an_average_of_zero()
    {
        // the schema allows a cost basis of 0 with shares (cost only has to be 0 without shares): average 0, P&L = the whole value
        await using var env = await OrderEnv.CreateAsync(pg, valkey);
        await OpenAsync(env, env.Alice);
        await PositionAsync(env, env.Alice, env.Symbol, quantity: 100_000_000, cost: 0);
        await env.SetPriceAsync("3.00000000");
        var items = await ItemsAsync(env, env.Alice);
        AssertItem(Assert.Single(items), env.Symbol, "1.00000000", "0.00000000", "1.00000000", "0.00000000", "3.00000000", "3.000000", "3.000000");
    }

    // ---------------------------------------------------------------- check 7: zero rows, empty, no account created

    [Fact]
    public async Task A_sold_out_row_is_not_listed()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey);
        var stem = NewStem();
        await OpenAsync(env, env.Alice);
        await PositionAsync(env, env.Alice, stem + "A", quantity: 0, cost: 0);
        await PositionAsync(env, env.Alice, stem + "B", quantity: 100_000_000, cost: 1_000_000);
        var items = await ItemsAsync(env, env.Alice);
        Assert.Equal(stem + "B", Text(Assert.Single(items), "symbol"));
    }

    [Fact]
    public async Task A_user_without_an_account_gets_an_empty_list_and_no_account()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey);
        Assert.Empty(await ItemsAsync(env, env.Alice));
        Assert.Equal(0, await env.Ledger.AccountCountAsync()); // a read never creates the account (D5)
        await OpenAsync(env, env.Bob);
        Assert.Empty(await ItemsAsync(env, env.Bob)); // an account with no positions
    }

    // ---------------------------------------------------------------- check 8: ownership

    [Fact]
    public async Task Another_users_positions_never_show_and_are_never_priced()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey);
        var stem = NewStem();
        await OpenAsync(env, env.Alice);
        await OpenAsync(env, env.Bob);
        await PositionAsync(env, env.Alice, stem + "A", quantity: 100_000_000, cost: 5_000_000); // 1 that cost 5
        await PositionAsync(env, env.Bob, stem + "A", quantity: 700_000_000, cost: 70_000_000); // 7 of the same symbol
        await PositionAsync(env, env.Bob, stem + "B", quantity: 100_000_000, cost: 1_000_000); // a symbol only Bob holds
        await env.SetPriceAsync("10.00000000", stem + "A");
        await env.SetPriceAsync("999.00000000", stem + "B");

        var alice = await ItemsAsync(env, env.Alice);
        AssertItem(Assert.Single(alice), stem + "A", "1.00000000", "0.00000000", "1.00000000", "5.00000000", "10.00000000", "10.000000", "5.000000");
        Assert.Equal(1, await PriceReadsOfOneListAsync(env, env.Alice)); // only her own symbol
        Assert.Equal(2, (await ItemsAsync(env, env.Bob)).Count);
    }

    // ---------------------------------------------------------------- check 9: agrees with the account summary

    [Fact]
    public async Task The_list_agrees_with_the_account_summary()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey);
        var stem = NewStem();
        await OpenAsync(env, env.Alice);
        await PositionAsync(env, env.Alice, stem + "A", quantity: 12_345_678, cost: 8_083_692_221);
        await env.SetPriceAsync("65432.10987654", stem + "A");
        await PositionAsync(env, env.Alice, stem + "B", quantity: 33_333_333, cost: 100_000_000);
        await env.SetPriceAsync("250.00000001", stem + "B");
        await PositionAsync(env, env.Alice, stem + "C", quantity: 300_000_001, cost: 1_234_567_890); // no price key
        await PositionAsync(env, env.Alice, stem + "D", quantity: 200_000_000, cost: 7_000_000, committed: 150_000_000); // committed, at 4: 8.000000
        await env.SetPriceAsync("4.00000000", stem + "D");
        await PositionAsync(env, env.Alice, stem + "E", quantity: 100_000_000, cost: 11_000_000); // an unusable price: counts at cost 11.000000
        await env.SetPriceAsync("0.00000000", stem + "E");

        var items = await ItemsAsync(env, env.Alice);
        // The summary counts a position without a usable price at its cost basis; the list shows null there and does not show the cost basis, so
        // the sum takes those costs from what the test inserted.
        var costs = new Dictionary<string, long> { [stem + "A"] = 8_083_692_221, [stem + "B"] = 100_000_000, [stem + "C"] = 1_234_567_890, [stem + "D"] = 7_000_000, [stem + "E"] = 11_000_000 };
        var sum = items.Sum(i => Text(i, "marketValue") is { } v ? Micro(v) : costs[Text(i, "symbol")!]);
        var account = await env.Ledger.GetAccountAsync(env.Ledger.TokenFor(env.Alice));
        Assert.Equal(sum, Micro(account.Body.GetProperty("positionsValue").GetString()!));
        Assert.Equal(8_078_037_593 + 83_333_332 + 1_234_567_890 + 8_000_000 + 11_000_000, sum); // 8078.037593 + 83.333332 + 1234.567890 + 8 + 11 = 9414.938815
    }

    // ---------------------------------------------------------------- check 10: Valkey unreachable

    [Fact]
    public async Task Valkey_down_with_positions_fails_closed_and_without_positions_answers()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey, redisOverride: Unreachable);
        await OpenAsync(env, env.Alice);
        Assert.Empty(await ItemsAsync(env, env.Alice)); // nothing held: no Valkey call

        await PositionAsync(env, env.Alice, env.Symbol, quantity: 100_000_000, cost: 4_321_000_000);
        var r = await ListAsync(env, env.Alice);
        Assert.Equal(500, r.Status);
        Assert.Equal("urn:pptrade:problem:internal", r.Body.GetProperty("type").GetString());
        Assert.False(r.Body.TryGetProperty("detail", out _), r.Raw);
        Assert.DoesNotContain("127.0.0.1", r.Raw);
        string all;
        lock (env.Ledger.Logs.Lines) all = string.Join("\n", env.Ledger.Logs.Lines);
        Assert.DoesNotContain("127.0.0.1:1", all);
    }
}
