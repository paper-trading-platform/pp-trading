using Ledger.Tests.Persistence;

namespace Ledger.Tests.Orders;

/// <summary>E6.5 D1: `fills.slippage_bps` records the slippage each fill was priced with (the setting can change later).</summary>
[Collection(PostgresCollection.Name)]
public class SlippageColumnTests(PostgresFixture pg)
{
    [Fact]
    public async Task The_fills_table_has_a_not_null_slippage_column_defaulting_to_zero_with_a_range_check()
    {
        await using var env = await Ledger.Tests.Accounts.LedgerEnv.CreateAsync(pg);
        Assert.Equal("NO", await env.ScalarAsync<string>("SELECT is_nullable FROM information_schema.columns WHERE table_name = 'fills' AND column_name = 'slippage_bps'"));
        Assert.Equal("0", await env.ScalarAsync<string>("SELECT column_default FROM information_schema.columns WHERE table_name = 'fills' AND column_name = 'slippage_bps'"));
        var check = await env.ScalarAsync<string>("SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname = 'ck_fills_slippage_range'");
        Assert.Contains("slippage_bps", check);
        Assert.Contains("9999", check);
    }

    [Fact]
    public async Task A_fill_with_slippage_outside_zero_to_9999_is_refused_by_the_database()
    {
        await using var env = await Ledger.Tests.Accounts.LedgerEnv.CreateAsync(pg);
        var account = Guid.NewGuid();
        var order = Guid.NewGuid();
        await env.ExecuteAsync("INSERT INTO accounts (id, cash_micro) VALUES (@a, 1000000000)", ("a", account));
        await env.ExecuteAsync("INSERT INTO orders (id, account_id, symbol, side, type, status, quantity) VALUES (@o, @a, 'BTCUSDT', 'buy', 'market', 'filled', 100000000)", ("o", order), ("a", account));
        foreach (var bad in new[] { -1, 10000 })
        {
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => env.ExecuteAsync(
                "INSERT INTO fills (id, order_id, account_id, symbol, side, quantity, price, notional_micro, slippage_bps) VALUES (gen_random_uuid(), @o, @a, 'BTCUSDT', 'buy', 100000000, 100, 1, @s)",
                ("o", order), ("a", account), ("s", (short)bad)));
            Assert.Contains("ck_fills_slippage_range", ex.Message);
        }
    }
}
