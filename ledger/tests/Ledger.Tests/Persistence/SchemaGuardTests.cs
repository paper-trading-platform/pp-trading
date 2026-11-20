using Npgsql;

namespace Ledger.Tests.Persistence;

// Guards added after the fresh-context review of E6.1: rows must agree with the rows they point to, history
// cannot be rewritten, and an order's state only moves forward.
public partial class SchemaTests
{
    private const string RestrictViolation = "23001";
    private const string ForeignKeyViolation = "23503";

    [Fact]
    public async Task Fills_MustMatchTheirOrder()
    {
        var cs = await MigratedAsync();
        var a = await AccountAsync(cs);
        var b = await AccountAsync(cs);
        var order = await OrderAsync(cs, a); // account a, BTCUSDT, buy, quantity 100000000
        const string insert =
            "INSERT INTO fills (id, order_id, account_id, symbol, side, quantity, price, notional_micro) VALUES (@id, @o, @a, @sym, @side, @q, 1, 1)";
        Task<int> Fill(Guid acc, string sym, string side, long q) => ExecAsync(cs, insert,
            ("id", Guid.NewGuid()), ("o", order), ("a", acc), ("sym", sym), ("side", side), ("q", q));
        Assert.Equal(ForeignKeyViolation, await SqlStateOfAsync(() => Fill(b, "BTCUSDT", "buy", 100000000))); // another account
        Assert.Equal(ForeignKeyViolation, await SqlStateOfAsync(() => Fill(a, "ETHUSDT", "buy", 100000000))); // another symbol
        Assert.Equal(ForeignKeyViolation, await SqlStateOfAsync(() => Fill(a, "BTCUSDT", "sell", 100000000))); // another side
        Assert.Equal(ForeignKeyViolation, await SqlStateOfAsync(() => Fill(a, "BTCUSDT", "buy", 999))); // another quantity
        Assert.Equal(1, await Fill(a, "BTCUSDT", "buy", 100000000));
    }

    [Theory]
    [InlineData("buy_fill", 5L, true, "wrong sign")]
    [InlineData("sell_fill", -5L, true, "wrong sign")]
    [InlineData("initial_deposit", -5L, false, "wrong sign")]
    [InlineData("buy_fill", -5L, false, "a fill entry without its fill")]
    [InlineData("initial_deposit", 5L, true, "a deposit that names a fill")]
    [InlineData("refund", 5L, false, "unknown kind")]
    public async Task LedgerEntries_KindSignAndFillLinkAreChecked(string kind, long amount, bool withFill, string why)
    {
        var cs = await MigratedAsync();
        var account = await AccountAsync(cs);
        var order = await OrderAsync(cs, account);
        await FillAsync(cs, account, order);
        var fill = await ScalarAsync<Guid>(cs, "SELECT id FROM fills LIMIT 1");
        var state = await SqlStateOfAsync(() => ExecAsync(cs,
            "INSERT INTO ledger_entries (account_id, kind, amount_micro, order_id, fill_id) VALUES (@a, @k, @m, @o, @f)",
            ("a", account), ("k", kind), ("m", amount), ("o", withFill ? order : null), ("f", withFill ? fill : null)));
        Assert.True(state == CheckViolation, why);
    }

    [Fact]
    public async Task LedgerEntry_MustMatchItsFill()
    {
        var cs = await MigratedAsync();
        var a = await AccountAsync(cs);
        var b = await AccountAsync(cs);
        var order = await OrderAsync(cs, a);
        var other = await OrderAsync(cs, a);
        await FillAsync(cs, a, order);
        var fill = await ScalarAsync<Guid>(cs, "SELECT id FROM fills LIMIT 1");
        const string insert = "INSERT INTO ledger_entries (account_id, kind, amount_micro, order_id, fill_id) VALUES (@a, 'buy_fill', -1, @o, @f)";
        Assert.Equal(ForeignKeyViolation, await SqlStateOfAsync(() => ExecAsync(cs, insert, ("a", b), ("o", order), ("f", fill))));
        Assert.Equal(ForeignKeyViolation, await SqlStateOfAsync(() => ExecAsync(cs, insert, ("a", a), ("o", other), ("f", fill))));
    }

    [Fact]
    public async Task History_CannotBeDeletedOrTruncated()
    {
        var cs = await MigratedAsync();
        var account = await AccountAsync(cs);
        var order = await OrderAsync(cs, account);
        await FillAsync(cs, account, order);
        foreach (var sql in new[]
                 {
                     "DELETE FROM fills", "TRUNCATE fills", "UPDATE fills SET price = 2",
                     "DELETE FROM orders", "TRUNCATE orders CASCADE",
                     "DELETE FROM accounts", "TRUNCATE accounts CASCADE",
                 })
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(cs, sql));
            Assert.True(ex.SqlState is RestrictViolation or "0A000", $"{sql} gave {ex.SqlState}: {ex.MessageText}");
        }
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM fills"));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM orders"));
    }

    [Fact]
    public async Task Orders_ReservationOnlyForAnOpenLimitBuy()
    {
        var cs = await MigratedAsync();
        var account = await AccountAsync(cs);
        const string insert =
            "INSERT INTO orders (id, account_id, symbol, side, type, status, quantity, limit_price, reserved_micro) VALUES (@id, @a, 'BTCUSDT', @side, @type, @status, 1, @lp, @r)";
        Task<int> Insert(string side, string type, string status, long? lp, long reserved) => ExecAsync(cs, insert,
            ("id", Guid.NewGuid()), ("a", account), ("side", side), ("type", type), ("status", status), ("lp", lp), ("r", reserved));
        Assert.Equal(1, await Insert("buy", "limit", "open", 100, 500));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => Insert("sell", "limit", "open", 100, 500)));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => Insert("sell", "market", "filled", null, 500)));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => Insert("buy", "limit", "filled", 100, 500)));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => Insert("buy", "limit", "cancelled", 100, 500)));
    }

    [Fact]
    public async Task Orders_TerminalStatesAreFinal_AndTheOrderItselfDoesNotChange()
    {
        var cs = await MigratedAsync();
        var account = await AccountAsync(cs);
        var open = Guid.NewGuid();
        await ExecAsync(cs,
            "INSERT INTO orders (id, account_id, symbol, side, type, status, quantity, limit_price) VALUES (@id, @a, 'BTCUSDT', 'buy', 'limit', 'open', 5, 100)",
            ("id", open), ("a", account));
        foreach (var change in new[] { "quantity = 6", "limit_price = 99", "symbol = 'ETHUSDT'", "side = 'sell'", "type = 'market'" })
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(cs, $"UPDATE orders SET {change} WHERE id = @id", ("id", open)));
            Assert.True(ex.SqlState is RestrictViolation or CheckViolation or ForeignKeyViolation, $"{change}: {ex.SqlState}");
        }
        Assert.Equal(1, await ExecAsync(cs, "UPDATE orders SET status = 'cancelled' WHERE id = @id AND status = 'open'", ("id", open)));
        Assert.Equal(RestrictViolation, await SqlStateOfAsync(() =>
            ExecAsync(cs, "UPDATE orders SET status = 'open' WHERE id = @id", ("id", open))));
        Assert.Equal(RestrictViolation, await SqlStateOfAsync(() =>
            ExecAsync(cs, "UPDATE orders SET status = 'filled' WHERE id = @id", ("id", open))));
    }

    [Fact]
    public async Task Text_ColumnsAreNotEmptyAndNotHuge()
    {
        var cs = await MigratedAsync();
        var account = await AccountAsync(cs);
        var huge = new string('k', 201);
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => ExecAsync(cs,
            "INSERT INTO idempotency_keys (account_id, key, request_hash, status) VALUES (@a, @k, 'h', 'in_progress')", ("a", account), ("k", huge))));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => ExecAsync(cs,
            "INSERT INTO idempotency_keys (account_id, key, request_hash, status) VALUES (@a, 'k', '', 'in_progress')", ("a", account))));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => ExecAsync(cs,
            "INSERT INTO outbox (topic, key, payload) VALUES ('', 'k', '{}'::jsonb)")));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => ExecAsync(cs,
            "INSERT INTO positions (account_id, symbol, quantity, committed_quantity, cost_basis_micro, realized_pnl_micro) VALUES (@a, '', 0, 0, 0, 0)", ("a", account))));
        // a position that holds nothing has no cost
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => ExecAsync(cs,
            "INSERT INTO positions (account_id, symbol, quantity, committed_quantity, cost_basis_micro, realized_pnl_micro) VALUES (@a, 'BTCUSDT', 0, 0, 5, 0)", ("a", account))));
    }
}
