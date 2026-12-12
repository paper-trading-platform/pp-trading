using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using Ledger.Tests.Accounts;
using Ledger.Tests.Orders;
using Ledger.Tests.Persistence;

namespace Ledger.Tests.Portfolio;

/// <summary>
/// An average-cost model of one symbol, written from ADR-010 and the E8.3 spec in BigInteger, NOT from the production code: a buy pays its
/// execution price (latest x (1 + bps), rounded UP to price units) x quantity rounded UP to micro-USD and adds that to the cost basis; a sell gets
/// its execution price (latest x (1 - bps), rounded DOWN) x quantity rounded DOWN, removes cost basis x sold / held rounded UP (everything on a
/// full sell), and adds proceeds - removed cost to the realized P&L.
/// </summary>
public sealed class AverageCostModel
{
    public BigInteger Quantity { get; private set; }   // scale 8
    public BigInteger CostBasis { get; private set; }  // micro-USD
    public BigInteger Realized { get; private set; }   // micro-USD
    public BigInteger CashFlow { get; private set; }   // micro-USD: + proceeds, - buys

    private static BigInteger Up(BigInteger a, BigInteger b) => BigInteger.DivRem(a, b, out var rest) + (rest > 0 ? 1 : 0); // a, b >= 0

    public static BigInteger Units8(string text)
    {
        var parts = text.Split('.');
        var fraction = (parts.Length == 2 ? parts[1] : "").PadRight(8, '0');
        return BigInteger.Parse(parts[0]) * 100_000_000 + BigInteger.Parse(fraction);
    }

    public void Apply(string side, string quantity, string latest, int bps)
    {
        var q = Units8(quantity);
        var p = Units8(latest);
        if (side == "buy")
        {
            var exec = Up(p * (10_000 + bps), 10_000);
            var paid = Up(exec * q, 10_000_000_000); // price 8 + quantity 8 - money 6 = 10 digits
            Quantity += q;
            CostBasis += paid;
            CashFlow -= paid;
        }
        else
        {
            var exec = p * (10_000 - bps) / 10_000;
            var proceeds = exec * q / 10_000_000_000;
            var removed = q == Quantity ? CostBasis : Up(CostBasis * q, Quantity);
            Realized += proceeds - removed;
            Quantity -= q;
            CostBasis -= removed;
            CashFlow += proceeds;
        }
    }

    public static string Money(BigInteger micro) =>
        (micro < 0 ? "-" : "") + $"{BigInteger.Abs(micro) / 1_000_000}.{(BigInteger.Abs(micro) % 1_000_000).ToString().PadLeft(6, '0')}";
}

/// <summary>
/// E8.3: GET /pnl/realized. The stored realized P&L that E6.5 writes on every sell (D1), proved against <see cref="AverageCostModel"/> and against
/// values worked out by hand, over real market orders. Every position row is listed, sorted by symbol in byte order (D2); a read never creates an
/// account (D3).
/// </summary>
[Collection(OrdersCollection.Name)]
public class RealizedPnlTests(PostgresFixture pg, ValkeyFixture valkey)
{
    private static readonly JsonSchema Schema = ContractFiles.Schema("contracts/openapi/ledger.yaml", "RealizedPnl");

    // ---------------------------------------------------------------- helpers

    private static Task<Reply> GetAsync(OrderEnv env, Guid user) => env.Ledger.SendAsync(HttpMethod.Get, "/pnl/realized", env.Ledger.TokenFor(user));

    /// <summary>The answer, checked against the contract's RealizedPnl.</summary>
    private static async Task<(string Total, List<(string Symbol, string Realized)> Items)> PnlAsync(OrderEnv env, Guid user)
    {
        var r = await GetAsync(env, user);
        Assert.Equal(200, r.Status);
        Assert.True(OrderEnv.Valid(Schema, JsonNode.Parse(r.Raw)!), r.Raw);
        var items = r.Body.GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("symbol").GetString()!, i.GetProperty("realized").GetString()!)).ToList();
        return (r.Body.GetProperty("total").GetString()!, items);
    }

    private static async Task TradeAsync(OrderEnv env, Guid user, string side, string quantity, string latest, string? symbol = null)
    {
        await env.SetPriceAsync(Price8(latest), symbol);
        var r = await env.PlaceAsync(user, env.Body(side, quantity, symbol));
        Assert.True(r.Status == 201, r.Raw);
    }

    /// <summary>A price as the published read model writes it: 8 decimals ("100" is "100.00000000").</summary>
    private static string Price8(string text)
    {
        var parts = text.Split('.');
        return parts[0] + "." + (parts.Length == 2 ? parts[1] : "").PadRight(8, '0');
    }

    private static string NewStem() => "R" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    private static long Micro(string text) => text.StartsWith('-') ? -OrderEnv.Units(text[1..]) : OrderEnv.Units(text);

    // ---------------------------------------------------------------- check 2: the table

    /// <summary>One step: a market order at a latest price, and the realized P&L of the symbol after it, worked out by hand.</summary>
    public sealed record Step(string Side, string Quantity, string Latest, string Realized);

    public static TheoryData<string, int, Step[]> Table => new()
    {
        // (a) buy 2 @ 100 pays 200.000000; sell all 2 @ 125 gets 250.000000 and removes the whole 200.000000: +50.000000
        { "a profit", 0, [new("buy", "2.00000000", "100", "0.000000"), new("sell", "2.00000000", "125", "50.000000")] },
        // (b) buy 1.5 @ 80 pays 120.000000; sell 1.5 @ 60.12345678: 90.185185175 rounded DOWN 90.185185; 90.185185 - 120 = -29.814815
        { "a loss", 0, [new("buy", "1.50000000", "80", "0.000000"), new("sell", "1.50000000", "60.12345678", "-29.814815")] },
        // (c) buy 1 @ 100 (100) and 2 @ 130 (260): 3 that cost 360, average 120.
        //     sell 1 @ 140: removes 360 x 1/3 = 120, gets 140: +20 (left 2 that cost 240)
        //     sell 0.5 @ 110: removes 240 x 0.5/2 = 60, gets 55: -5, realized 15 (left 1.5 that cost 180)
        //     sell 1.5 @ 150: the whole 180, gets 225: +45, realized 60 (left 0 that cost 0)
        {
            "two buys then three partial sells to zero", 0,
            [
                new("buy", "1.00000000", "100", "0.000000"), new("buy", "2.00000000", "130", "0.000000"),
                new("sell", "1.00000000", "140", "20.000000"), new("sell", "0.50000000", "110", "15.000000"), new("sell", "1.50000000", "150", "60.000000"),
            ]
        },
        // (d) buy 3 @ 33.33333333: 99.99999999 rounded UP 100.000000.
        //     sell 1 @ 40: removes 100 x 1/3 = 33.3333333… rounded UP 33.333334 (DOWN would be …333): 40 - 33.333334 = 6.666666 (left 66.666666)
        //     sell 1 @ 40: removes 66.666666 x 1/2 = 33.333333 exactly: +6.666667, realized 13.333333 (left 33.333333)
        //     sell 1 @ 40: the whole 33.333333: +6.666667, realized 20.000000
        {
            "removed cost rounded up", 0,
            [
                new("buy", "3.00000000", "33.33333333", "0.000000"),
                new("sell", "1.00000000", "40", "6.666666"), new("sell", "1.00000000", "40", "13.333333"), new("sell", "1.00000000", "40", "20.000000"),
            ]
        },
        // (e) buy 1 @ 50, sell 1 @ 70: +20 (sold out, cost 0). Buy 2 @ 60: the cost basis starts again at 120 (not 120 + anything left).
        //     sell 1 @ 55: removes 120 x 1/2 = 60, gets 55: -5, realized 15.000000 (left 1 that cost 60)
        {
            "sell out, buy again, sell again", 0,
            [
                new("buy", "1.00000000", "50", "0.000000"), new("sell", "1.00000000", "70", "20.000000"),
                new("buy", "2.00000000", "60", "20.000000"), new("sell", "1.00000000", "55", "15.000000"),
            ]
        },
        // (f) slippage 5 bps on both sides.
        //     buy 0.3 @ 123.45678901: exec 123.45678901 x 1.0005 = 123.518517404… UP 123.51851741; x 0.3 = 37.055555223 UP 37.055556
        //     buy 0.2 @ 120: exec 120.06; x 0.2 = 24.012000; 0.5 that cost 61.067556
        //     sell 0.25 @ 130: exec 130 x 0.9995 = 129.935; x 0.25 = 32.48375 → 32.483750; removes 61.067556 x 0.25/0.5 = 30.533778: +1.949972
        //     sell 0.25 @ 125: exec 124.9375; x 0.25 = 31.234375; the whole 30.533778: +0.700597, realized 2.650569
        {
            "slippage on both sides", 5,
            [
                new("buy", "0.30000000", "123.45678901", "0.000000"), new("buy", "0.20000000", "120", "0.000000"),
                new("sell", "0.25000000", "130", "1.949972"), new("sell", "0.25000000", "125", "2.650569"),
            ]
        },
    };

    [Theory]
    [MemberData(nameof(Table))]
    public async Task Each_sequence_gives_the_hand_value_the_model_value_and_the_stored_value(string name, int bps, Step[] steps)
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey, slippage: bps.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var model = new AverageCostModel();
        foreach (var step in steps)
        {
            await TradeAsync(env, env.Alice, step.Side, step.Quantity, step.Latest);
            model.Apply(step.Side, step.Quantity, step.Latest, bps);

            Assert.True(step.Realized == AverageCostModel.Money(model.Realized), $"{name}: the model says {AverageCostModel.Money(model.Realized)} after {step}");
            var (total, items) = await PnlAsync(env, env.Alice);
            Assert.Equal(new[] { (env.Symbol, step.Realized) }, items);
            Assert.Equal(step.Realized, total);

            // what E6.5 stored agrees with the model too: quantity and cost basis, not only the realized P&L
            var (quantity, cost, realized) = await env.PositionAsync(env.Alice);
            Assert.Equal((model.Quantity, model.CostBasis, model.Realized), ((BigInteger)quantity, (BigInteger)cost, (BigInteger)realized));
        }
        Assert.Equal(100_000_000_000 + (long)model.CashFlow, await env.CashAsync(env.Alice));
    }

    // ---------------------------------------------------------------- check 3: several symbols and the total

    [Fact]
    public async Task Several_symbols_are_sorted_by_symbol_and_the_total_is_their_sum()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey, slippage: "0");
        var stem = NewStem();
        string a = stem + "A", b = stem + "B", z = stem + "Z9";
        foreach (var s in new[] { a, b, z }) env.MarketData.Set(s);

        // traded in the order Z9, A, B; listed A, B, Z9
        await TradeAsync(env, env.Alice, "buy", "1.00000000", "10", z);   // Z9: buy 1 @ 10, sell 1 @ 4: -6.000000
        await TradeAsync(env, env.Alice, "sell", "1.00000000", "4", z);
        await TradeAsync(env, env.Alice, "buy", "2.00000000", "50", a);   // A: buy 2 @ 50 (100), sell 1 @ 80 removes 50: +30.000000
        await TradeAsync(env, env.Alice, "sell", "1.00000000", "80", a);
        await TradeAsync(env, env.Alice, "buy", "3.00000000", "33.33333333", b); // B: as table (d)'s first sell: +6.666666
        await TradeAsync(env, env.Alice, "sell", "1.00000000", "40", b);

        var (total, items) = await PnlAsync(env, env.Alice);
        Assert.Equal(new[] { (a, "30.000000"), (b, "6.666666"), (z, "-6.000000") }, items);
        Assert.Equal("30.666666", total); // 30 + 6.666666 - 6: a negative item counts, and every item counts
    }

    [Fact]
    public async Task A_negative_total_is_a_signed_money_string()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey, slippage: "0");
        await TradeAsync(env, env.Alice, "buy", "1.00000000", "10");
        await TradeAsync(env, env.Alice, "sell", "1.00000000", "9.99999999"); // 9.99999999 rounded DOWN 9.999999: -0.000001
        var (total, items) = await PnlAsync(env, env.Alice);
        Assert.Equal(new[] { (env.Symbol, "-0.000001") }, items);
        Assert.Equal("-0.000001", total);
    }

    // ---------------------------------------------------------------- check 4: which rows are listed (D2)

    [Fact]
    public async Task A_symbol_only_bought_a_break_even_sell_and_a_sold_out_symbol_are_all_listed()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey, slippage: "0");
        var stem = NewStem();
        string held = stem + "B", even = stem + "E", gone = stem + "G";
        foreach (var s in new[] { held, even, gone }) env.MarketData.Set(s);

        await TradeAsync(env, env.Alice, "buy", "1.00000000", "100", held);   // only bought: 0.000000
        await TradeAsync(env, env.Alice, "buy", "2.00000000", "100", even);   // sell 1 @ 100 removes 100: break-even, 0.000000, still holding 1
        await TradeAsync(env, env.Alice, "sell", "1.00000000", "100", even);
        await TradeAsync(env, env.Alice, "buy", "1.00000000", "100", gone);   // sold out at 101: +1.000000, quantity 0
        await TradeAsync(env, env.Alice, "sell", "1.00000000", "101", gone);

        var (total, items) = await PnlAsync(env, env.Alice);
        Assert.Equal(new[] { (held, "0.000000"), (even, "0.000000"), (gone, "1.000000") }, items);
        Assert.Equal("1.000000", total);
        Assert.Equal(0, await env.Ledger.ScalarAsync<long>("SELECT quantity FROM positions WHERE account_id = @a AND symbol = @s", ("a", env.Alice), ("s", gone)));
    }

    [Fact]
    public async Task Symbols_are_sorted_in_byte_order()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey, slippage: "0");
        var stem = NewStem();
        // byte order puts digits before letters: "…1" < "…A" < "…AB" < "…B". Valid symbols are only [A-Z0-9], whose byte order is also the
        // default collation's, so this proves the ORDER BY, not COLLATE "C" itself (which only pins the order to bytes whatever the database's locale).
        string[] symbols = [stem + "B", stem + "AB", stem + "1", stem + "A"];
        foreach (var s in symbols)
        {
            env.MarketData.Set(s);
            await TradeAsync(env, env.Alice, "buy", "1.00000000", "1", s);
        }
        var (_, items) = await PnlAsync(env, env.Alice);
        Assert.Equal(new[] { stem + "1", stem + "A", stem + "AB", stem + "B" }, items.Select(i => i.Symbol));
    }

    // ---------------------------------------------------------------- check 5: empty and no account (D3)

    [Fact]
    public async Task A_user_without_an_account_gets_zero_and_no_items_and_no_account_is_created()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey);
        var (total, items) = await PnlAsync(env, env.Alice);
        Assert.Equal("0.000000", total);
        Assert.Empty(items);
        Assert.Equal(0, await env.Ledger.ScalarAsync<long>("SELECT count(*) FROM accounts WHERE id = @a", ("a", env.Alice)));
    }

    [Fact]
    public async Task An_account_without_positions_gets_zero_and_no_items()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey);
        Assert.Equal(200, (await env.Ledger.GetAccountAsync(env.Ledger.TokenFor(env.Alice))).Status);
        Assert.Equal(1, await env.Ledger.ScalarAsync<long>("SELECT count(*) FROM accounts WHERE id = @a", ("a", env.Alice))); // the account exists
        var (total, items) = await PnlAsync(env, env.Alice);
        Assert.Equal("0.000000", total);
        Assert.Empty(items);
    }

    [Fact]
    public async Task No_token_is_a_401()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey);
        Assert.Equal(401, (await env.Ledger.SendAsync(HttpMethod.Get, "/pnl/realized", null)).Status);
        Assert.Equal(401, (await env.Ledger.SendAsync(HttpMethod.Get, "/pnl/realized", "not-a-token")).Status);
    }

    [Fact]
    public async Task A_token_with_no_permission_at_all_is_enough()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey);
        var token = Tokens.Mint(env.Ledger.Key, env.Alice, env.Ledger.Time.GetUtcNow(), perms: []);
        var r = await env.Ledger.SendAsync(HttpMethod.Get, "/pnl/realized", token);
        Assert.Equal(200, r.Status);
    }

    [Fact]
    public async Task A_total_beyond_the_money_range_is_a_500_never_a_wrapped_number()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey);
        Assert.Equal(200, (await env.Ledger.GetAccountAsync(env.Ledger.TokenFor(env.Alice))).Status);
        var stem = NewStem();
        foreach (var s in new[] { stem + "A", stem + "B" })
        {
            await env.Ledger.ExecuteAsync(
                "INSERT INTO positions (account_id, symbol, quantity, committed_quantity, cost_basis_micro, realized_pnl_micro) VALUES (@a, @s, 0, 0, 0, @r)",
                ("a", env.Alice), ("s", s), ("r", long.MaxValue - 1));
        }
        var r = await GetAsync(env, env.Alice);
        Assert.Equal(500, r.Status);
        Assert.Equal("urn:pptrade:problem:internal", r.Body.GetProperty("type").GetString());
        Assert.DoesNotContain("-", r.Raw.Replace("urn:pptrade:problem:internal", "")); // no wrapped (negative) total leaks
    }

    // ---------------------------------------------------------------- check 6: the identity with E8.1 and E8.2

    [Fact]
    public async Task Equity_minus_the_start_is_realized_plus_unrealized_exactly()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey, slippage: "0");
        var stem = NewStem();
        string x = stem + "X", y = stem + "Y", w = stem + "W";
        foreach (var s in new[] { x, y, w }) env.MarketData.Set(s);

        // X: buy 0.7 @ 61.23456789 (42.864198 up), buy 1.1 @ 64.98765432 (71.486420 up), sell 0.9 @ 70.11111111 (63.099999 down) removes
        //    114.350618 x 0.9/1.8 = 57.175309: realized 5.924690, 0.9 left that cost 57.175309
        await TradeAsync(env, env.Alice, "buy", "0.70000000", "61.23456789", x);
        await TradeAsync(env, env.Alice, "buy", "1.10000000", "64.98765432", x);
        await TradeAsync(env, env.Alice, "sell", "0.90000000", "70.11111111", x);
        // Y: as table (d)'s first sell: realized 6.666666, 2 left that cost 66.666666
        await TradeAsync(env, env.Alice, "buy", "3.00000000", "33.33333333", y);
        await TradeAsync(env, env.Alice, "sell", "1.00000000", "40", y);
        // W: sold out at a loss, nothing held: realized -0.5
        await TradeAsync(env, env.Alice, "buy", "0.50000000", "3", w);
        await TradeAsync(env, env.Alice, "sell", "0.50000000", "2", w);
        // every held position priced, at prices that do not divide evenly
        await env.SetPriceAsync(Price8("66.66666667"), x);
        await env.SetPriceAsync("31.31313131", y);

        var account = await env.Ledger.GetAccountAsync(env.Ledger.TokenFor(env.Alice));
        Assert.Equal(200, account.Status);
        var positions = await env.Ledger.SendAsync(HttpMethod.Get, "/positions", env.Ledger.TokenFor(env.Alice));
        Assert.Equal(200, positions.Status);
        var unrealized = positions.Body.GetProperty("items").EnumerateArray().Sum(i => Micro(i.GetProperty("unrealizedPnl").GetString()!));
        var (total, _) = await PnlAsync(env, env.Alice);

        Assert.Equal("12.091356", total); // 5.924690 + 6.666666 - 0.5
        Assert.Equal(Micro(account.Body.GetProperty("equity").GetString()!) - 100_000_000_000, Micro(total) + unrealized);
    }

    // ---------------------------------------------------------------- check 7: ownership

    [Fact]
    public async Task Bobs_sells_never_change_Alices_numbers_or_her_list()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey, slippage: "0");
        var stem = NewStem();
        var bobOnly = stem + "B";
        env.MarketData.Set(bobOnly);

        await TradeAsync(env, env.Alice, "buy", "2.00000000", "100");
        await TradeAsync(env, env.Alice, "sell", "1.00000000", "110"); // Alice: +10.000000
        var before = await PnlAsync(env, env.Alice);

        await TradeAsync(env, env.Bob, "buy", "5.00000000", "110");     // Bob, the same symbol and one of his own
        await TradeAsync(env, env.Bob, "sell", "5.00000000", "90");
        await TradeAsync(env, env.Bob, "buy", "1.00000000", "7", bobOnly);
        await TradeAsync(env, env.Bob, "sell", "1.00000000", "8", bobOnly);

        var after = await PnlAsync(env, env.Alice);
        Assert.Equal("10.000000", after.Total);
        Assert.Equal(before.Items, after.Items);
        Assert.Equal(new[] { (env.Symbol, "10.000000") }, after.Items);

        var bob = await PnlAsync(env, env.Bob);
        Assert.Equal(new[] { (env.Symbol, "-100.000000"), (bobOnly, "1.000000") }.OrderBy(i => i.Item1, StringComparer.Ordinal), bob.Items);
    }
}
