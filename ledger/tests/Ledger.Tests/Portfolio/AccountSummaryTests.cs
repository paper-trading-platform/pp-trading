using System.Text.Json.Nodes;
using Json.Schema;
using Ledger.Tests.Accounts;
using Ledger.Tests.Orders;
using Ledger.Tests.Persistence;

namespace Ledger.Tests.Portfolio;

/// <summary>
/// E8.1: GET /account values each position at its latest price, like a sale and rounded down (ADR-010; the contract's rule for positions), or at its
/// cost basis when there is no usable price, from one consistent database read. Expected values are worked out by hand in the comments.
/// </summary>
[Collection(OrdersCollection.Name)]
public class AccountSummaryTests(PostgresFixture pg, ValkeyFixture valkey)
{
    private static readonly JsonSchema AccountSchema = ContractFiles.Schema("contracts/openapi/ledger.yaml", "Account");
    private const string Unreachable = "127.0.0.1:1,connectTimeout=500,abortConnect=false,syncTimeout=500,asyncTimeout=500";

    // ---------------------------------------------------------------- helpers

    private static string NewSymbol() => "S" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();

    private static Task<Reply> SummaryAsync(OrderEnv env, Guid user) => env.Ledger.GetAccountAsync(env.Ledger.TokenFor(user));

    /// <summary>Creates the account the normal way (the first GET), so its cash is the real 100,000.000000.</summary>
    private static async Task OpenAsync(OrderEnv env, Guid user) => Assert.Equal(200, (await SummaryAsync(env, user)).Status);

    private static Task PositionAsync(OrderEnv env, Guid user, string symbol, long quantity, long cost, long committed = 0) => env.Ledger.ExecuteAsync(
        "INSERT INTO positions (account_id, symbol, quantity, committed_quantity, cost_basis_micro, realized_pnl_micro) VALUES (@a, @s, @q, @c, @b, 0)",
        ("a", user), ("s", symbol), ("q", quantity), ("c", committed), ("b", cost));

    /// <summary>The prices (HGETs) one summary request reads from Valkey.</summary>
    private static async Task<long> PriceReadsOfOneSummaryAsync(OrderEnv env, Guid user)
    {
        var before = await env.ValkeyHgetsAsync();
        Assert.Equal(200, (await SummaryAsync(env, user)).Status);
        return await env.ValkeyHgetsAsync() - before;
    }

    private static string Field(Reply r, string name) => r.Body.GetProperty(name).GetString()!;

    private static void AssertNumbers(Reply r, string cash, string reserved, string positions, string equity)
    {
        Assert.Equal(200, r.Status);
        Assert.True(OrderEnv.Valid(AccountSchema, JsonNode.Parse(r.Raw)!), r.Raw);
        Assert.Equal(cash, Field(r, "cash"));
        Assert.Equal(reserved, Field(r, "reservedCash"));
        Assert.Equal(positions, Field(r, "positionsValue"));
        Assert.Equal(equity, Field(r, "equity"));
    }

    private static string AllLogs(OrderEnv env)
    {
        lock (env.Ledger.Logs.Lines) return string.Join("\n", env.Ledger.Logs.Lines);
    }

    // ---------------------------------------------------------------- check 2: no positions, no Valkey

    [Fact]
    public async Task An_account_without_positions_answers_without_valkey()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey, redisOverride: Unreachable);
        AssertNumbers(await SummaryAsync(env, env.Alice), "100000.000000", "0.000000", "0.000000", "100000.000000");
    }

    [Fact]
    public async Task A_sold_out_position_is_skipped_and_needs_no_valkey()
    {
        // a full sell leaves the row with quantity 0 and cost 0; it is worth nothing and needs no price
        await using var env = await OrderEnv.CreateAsync(pg, valkey, redisOverride: Unreachable);
        await OpenAsync(env, env.Alice);
        await PositionAsync(env, env.Alice, NewSymbol(), quantity: 0, cost: 0);
        AssertNumbers(await SummaryAsync(env, env.Alice), "100000.000000", "0.000000", "0.000000", "100000.000000");
    }

    // ---------------------------------------------------------------- check 3: hand-computed valuation, rounded down

    [Fact]
    public async Task Each_position_is_valued_like_a_sale_rounded_down_and_the_values_are_summed()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey);
        string a = NewSymbol(), b = NewSymbol();
        await OpenAsync(env, env.Alice);
        // A: 0.12345678 at 123.45678901 = 15.2415776403139878 USD: down is 15.241577 (up would be 15.241578). Cost 15.000000 is ignored.
        await PositionAsync(env, env.Alice, a, quantity: 12_345_678, cost: 15_000_000);
        await env.SetPriceAsync("123.45678901", a);
        // B: 2.00000000 at 50000.00000000 = 100000.000000 exactly. Cost 90000.000000 is ignored.
        await PositionAsync(env, env.Alice, b, quantity: 200_000_000, cost: 90_000_000_000);
        await env.SetPriceAsync("50000.00000000", b);

        // positions 15.241577 + 100000.000000 = 100015.241577; equity 100000 + 0 + 100015.241577
        AssertNumbers(await SummaryAsync(env, env.Alice), "100000.000000", "0.000000", "100015.241577", "200015.241577");
        Assert.Equal(2, await PriceReadsOfOneSummaryAsync(env, env.Alice)); // one read per symbol held, nothing else
    }

    // ---------------------------------------------------------------- checks 4 and 5: no usable price means cost

    [Fact]
    public async Task A_position_without_a_price_counts_at_exactly_its_cost_basis()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey);
        string priced = NewSymbol(), unpriced = NewSymbol();
        await OpenAsync(env, env.Alice);
        await PositionAsync(env, env.Alice, priced, quantity: 12_345_678, cost: 15_000_000);
        await env.SetPriceAsync("123.45678901", priced); // 15.241577, as above
        await PositionAsync(env, env.Alice, unpriced, quantity: 300_000_001, cost: 1_234_567_890); // no key: 1234.567890, the cost itself
        // 15.241577 + 1234.567890 = 1249.809467
        AssertNumbers(await SummaryAsync(env, env.Alice), "100000.000000", "0.000000", "1249.809467", "101249.809467");
    }

    [Theory]
    [InlineData("0.00000000")]
    [InlineData("12.5")]
    [InlineData("-1.00000000")]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("99999999999999.00000000")]
    public async Task An_unusable_price_counts_as_no_price(string raw)
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey);
        await OpenAsync(env, env.Alice);
        await PositionAsync(env, env.Alice, env.Symbol, quantity: 100_000_000, cost: 4_321_000_000); // 1 share that cost 4321.000000
        await env.SetRawPriceAsync(raw);
        AssertNumbers(await SummaryAsync(env, env.Alice), "100000.000000", "0.000000", "4321.000000", "104321.000000");
    }

    // ---------------------------------------------------------------- check 6: committed shares are still owned

    [Fact]
    public async Task Shares_committed_to_open_limit_sells_are_still_valued()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey);
        await OpenAsync(env, env.Alice);
        // 2.00000000 held, 1.50000000 committed: the value is still 2 x 50000 = 100000.000000 (not 0.5 x 50000 = 25000.000000)
        await PositionAsync(env, env.Alice, env.Symbol, quantity: 200_000_000, cost: 1_000_000, committed: 150_000_000);
        await env.SetPriceAsync("50000.00000000");
        AssertNumbers(await SummaryAsync(env, env.Alice), "100000.000000", "0.000000", "100000.000000", "200000.000000");
    }

    // ---------------------------------------------------------------- check 7: reserved cash counts once

    [Fact]
    public async Task Reserved_cash_counts_once_next_to_priced_positions()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey);
        await OpenAsync(env, env.Alice);
        await env.Ledger.ExecuteAsync("UPDATE accounts SET reserved_micro = 10000000000 WHERE id = @a", ("a", env.Alice)); // 10,000.000000 held
        await PositionAsync(env, env.Alice, env.Symbol, quantity: 12_345_678, cost: 15_000_000);
        await env.SetPriceAsync("123.45678901");
        // free 90000 + reserved 10000 + positions 15.241577 = 100015.241577
        AssertNumbers(await SummaryAsync(env, env.Alice), "90000.000000", "10000.000000", "15.241577", "100015.241577");
    }

    // ---------------------------------------------------------------- check 8: ownership

    [Fact]
    public async Task Another_users_positions_never_change_the_summary_or_what_it_reads()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey);
        string shared = NewSymbol(), bobs = NewSymbol();
        await OpenAsync(env, env.Alice);
        await OpenAsync(env, env.Bob);
        await PositionAsync(env, env.Alice, shared, quantity: 100_000_000, cost: 1_000_000); // 1 share
        await PositionAsync(env, env.Bob, shared, quantity: 700_000_000, cost: 1_000_000); // 7 shares of the same symbol
        await PositionAsync(env, env.Bob, bobs, quantity: 100_000_000, cost: 5_000_000_000); // a symbol only Bob holds
        await env.SetPriceAsync("10.00000000", shared);
        await env.SetPriceAsync("999.00000000", bobs);

        AssertNumbers(await SummaryAsync(env, env.Alice), "100000.000000", "0.000000", "10.000000", "100010.000000"); // her 1 share at 10
        Assert.Equal(1, await PriceReadsOfOneSummaryAsync(env, env.Alice)); // only her own symbol is read
        AssertNumbers(await SummaryAsync(env, env.Bob), "100000.000000", "0.000000", "1069.000000", "101069.000000"); // 7 x 10 + 1 x 999
    }

    // ---------------------------------------------------------------- check 9: Valkey down fails closed

    [Fact]
    public async Task Valkey_down_with_positions_fails_closed_with_the_plain_500()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey, redisOverride: Unreachable);
        await OpenAsync(env, env.Alice);
        await PositionAsync(env, env.Alice, env.Symbol, quantity: 100_000_000, cost: 4_321_000_000);
        var r = await SummaryAsync(env, env.Alice);
        Assert.Equal(500, r.Status);
        Assert.Equal("urn:pptrade:problem:internal", Field(r, "type"));
        Assert.False(r.Body.TryGetProperty("detail", out _), r.Raw);
        Assert.DoesNotContain("4321", r.Raw); // no silent answer at cost
        Assert.DoesNotContain("127.0.0.1", r.Raw);
        Assert.DoesNotContain("127.0.0.1:1", AllLogs(env)); // no address with a possible credential reaches a log
    }

    // ---------------------------------------------------------------- check 10: one read, never half an order

    [Fact]
    public async Task A_summary_never_shows_half_of_an_order()
    {
        // 40 buys of 1.00000000 at 100.00000000 with slippage 0: each moves exactly 100.000000 from cash into a position worth exactly 100.000000 at
        // that price, so every consistent summary has equity 100000.000000. Cash read without its position (or the reverse) would show 99900 or 100100.
        await using var env = await OrderEnv.CreateAsync(pg, valkey, slippage: "0");
        await env.SetPriceAsync("100.00000000");
        await OpenAsync(env, env.Alice);

        using var done = new CancellationTokenSource();
        var seen = new List<string>();
        var poller = Task.Run(async () =>
        {
            while (!done.IsCancellationRequested)
            {
                var r = await SummaryAsync(env, env.Alice);
                Assert.Equal(200, r.Status);
                lock (seen) seen.Add(Field(r, "equity") + " cash " + Field(r, "cash"));
            }
        });
        var buys = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => env.BuyAsync(env.Alice, "1.00000000")));
        done.Cancel();
        await poller;

        Assert.All(buys, b => Assert.Equal(201, b.Status));
        AssertNumbers(await SummaryAsync(env, env.Alice), "96000.000000", "0.000000", "4000.000000", "100000.000000");
        Assert.All(seen, s => Assert.StartsWith("100000.000000 ", s));
        // the test means something only if some summaries were taken while the buys were in flight (cash strictly between the two ends)
        var midRun = seen.Count(s => s is not "100000.000000 cash 100000.000000" and not "100000.000000 cash 96000.000000");
        Assert.True(midRun > 0, $"no summary was taken during the buys ({seen.Count} taken)");
    }
}
