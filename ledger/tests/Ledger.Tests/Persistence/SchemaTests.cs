using Ledger.Api.Infrastructure;
using Npgsql;

namespace Ledger.Tests.Persistence;

// The schema's promises, each proved against a real PostgreSQL (docs/wp/E6.1.md). The database itself must
// refuse the bad row: no code of ours is involved except the migration.
[Collection(PostgresCollection.Name)]
public partial class SchemaTests(PostgresFixture pg)
{
    private const string CheckViolation = "23514";
    private const string UniqueViolation = "23505";

    private async Task<string> MigratedAsync()
    {
        var cs = await pg.NewDatabaseAsync();
        await LedgerDatabase.MigrateAsync(cs);
        return cs;
    }

    private static async Task<int> ExecAsync(string cs, string sql, params (string, object?)[] args)
    {
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(string cs, string sql)
    {
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<string> SqlStateOfAsync(Func<Task> action)
    {
        var ex = await Assert.ThrowsAsync<PostgresException>(action);
        return ex.SqlState;
    }

    private static async Task<Guid> AccountAsync(string cs, long cash = 100_000_000_000, long reserved = 0)
    {
        var id = Guid.NewGuid();
        await ExecAsync(cs, "INSERT INTO accounts (id, cash_micro, reserved_micro) VALUES (@id, @c, @r)",
            ("id", id), ("c", cash), ("r", reserved));
        return id;
    }

    private static async Task<Guid> OrderAsync(string cs, Guid account, string side = "buy", string status = "filled")
    {
        var id = Guid.NewGuid();
        await ExecAsync(cs,
            "INSERT INTO orders (id, account_id, symbol, side, type, status, quantity) VALUES (@id, @a, 'BTCUSDT', @s, 'market', @st, 100000000)",
            ("id", id), ("a", account), ("s", side), ("st", status));
        return id;
    }

    private static Task<int> FillAsync(string cs, Guid account, Guid order) => ExecAsync(cs,
        "INSERT INTO fills (id, order_id, account_id, symbol, side, quantity, price, notional_micro) VALUES (@id, @o, @a, 'BTCUSDT', 'buy', 100000000, 6543210987654, 65432109876)",
        ("id", Guid.NewGuid()), ("o", order), ("a", account));

    [Fact]
    public async Task Migration_AppliesToAnEmptyDatabase_AndAgainChangesNothing()
    {
        var cs = await pg.NewDatabaseAsync();
        await LedgerDatabase.MigrateAsync(cs);
        var tables = await ScalarAsync<long>(cs,
            "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name IN ('accounts','orders','fills','ledger_entries','positions','outbox','idempotency_keys')");
        Assert.Equal(7L, tables);
        var before = await ScalarAsync<string>(cs, "SELECT string_agg(\"MigrationId\", ',' ORDER BY \"MigrationId\") FROM \"__EFMigrationsHistory\"");

        await LedgerDatabase.MigrateAsync(cs); // a second run on an up-to-date database

        Assert.Equal(before, await ScalarAsync<string>(cs, "SELECT string_agg(\"MigrationId\", ',' ORDER BY \"MigrationId\") FROM \"__EFMigrationsHistory\""));
        Assert.Equal(7L, await ScalarAsync<long>(cs,
            "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name IN ('accounts','orders','fills','ledger_entries','positions','outbox','idempotency_keys')"));
    }

    [Fact]
    public async Task Constraints_RejectNegativeCash_NegativeReservation_AndReservationAboveCash()
    {
        var cs = await MigratedAsync();
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => AccountAsync(cs, cash: -1)));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => AccountAsync(cs, cash: 10, reserved: -1)));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => AccountAsync(cs, cash: 10, reserved: 11)));
        var ok = await AccountAsync(cs, cash: 10, reserved: 10); // a full reservation is allowed
        // an update that would spend reserved cash is refused too
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() =>
            ExecAsync(cs, "UPDATE accounts SET cash_micro = 9 WHERE id = @id", ("id", ok))));
    }

    [Fact]
    public async Task Fills_OneFillPerOrder()
    {
        var cs = await MigratedAsync();
        var account = await AccountAsync(cs);
        var order = await OrderAsync(cs, account);
        Assert.Equal(1, await FillAsync(cs, account, order));
        Assert.Equal(UniqueViolation, await SqlStateOfAsync(() => FillAsync(cs, account, order)));

        // and from two parallel transactions: exactly one wins
        var order2 = await OrderAsync(cs, account);
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
        {
            try
            {
                await FillAsync(cs, account, order2);
                return "ok";
            }
            catch (PostgresException e)
            {
                return e.SqlState;
            }
        }));
        Assert.Equal(1, results.Count(r => r == "ok"));
        Assert.Equal(1, results.Count(r => r == UniqueViolation));
    }

    [Fact]
    public async Task Positions_CannotOversell()
    {
        var cs = await MigratedAsync();
        var account = await AccountAsync(cs);
        const string insert =
            "INSERT INTO positions (account_id, symbol, quantity, committed_quantity, cost_basis_micro, realized_pnl_micro) VALUES (@a, 'BTCUSDT', @q, @c, 0, 0)";
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => ExecAsync(cs, insert, ("a", account), ("q", 5L), ("c", 6L))));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => ExecAsync(cs, insert, ("a", account), ("q", -1L), ("c", 0L))));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => ExecAsync(cs, insert, ("a", account), ("q", 5L), ("c", -1L))));
        Assert.Equal(1, await ExecAsync(cs, insert, ("a", account), ("q", 5L), ("c", 5L))); // all shares committed is allowed
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() =>
            ExecAsync(cs, "UPDATE positions SET quantity = 4 WHERE account_id = @a", ("a", account))));
        Assert.Equal(UniqueViolation, await SqlStateOfAsync(() => ExecAsync(cs, insert, ("a", account), ("q", 1L), ("c", 0L))));
    }

    [Fact]
    public async Task LedgerEntries_AreAppendOnly()
    {
        var cs = await MigratedAsync();
        var account = await AccountAsync(cs);
        Assert.Equal(1, await ExecAsync(cs,
            "INSERT INTO ledger_entries (account_id, kind, amount_micro) VALUES (@a, 'initial_deposit', 100000000000)", ("a", account)));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => ExecAsync(cs,
            "INSERT INTO ledger_entries (account_id, kind, amount_micro) VALUES (@a, 'initial_deposit', 0)", ("a", account))));
        var update = await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(cs, "UPDATE ledger_entries SET amount_micro = 1 WHERE account_id = @a", ("a", account)));
        Assert.Contains("append-only", update.MessageText);
        var delete = await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(cs, "DELETE FROM ledger_entries WHERE account_id = @a", ("a", account)));
        Assert.Contains("append-only", delete.MessageText);
        var truncate = await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(cs, "TRUNCATE ledger_entries"));
        Assert.Contains("append-only", truncate.MessageText);
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM ledger_entries"));
    }

    [Fact]
    public async Task LedgerEntries_OnePerFill()
    {
        var cs = await MigratedAsync();
        var account = await AccountAsync(cs);
        var order = await OrderAsync(cs, account);
        await FillAsync(cs, account, order);
        var fill = await ScalarAsync<Guid>(cs, "SELECT id FROM fills LIMIT 1");
        const string insert = "INSERT INTO ledger_entries (account_id, kind, amount_micro, order_id, fill_id) VALUES (@a, 'buy_fill', -1, @o, @f)";
        Assert.Equal(1, await ExecAsync(cs, insert, ("a", account), ("o", order), ("f", fill)));
        Assert.Equal(UniqueViolation, await SqlStateOfAsync(() => ExecAsync(cs, insert, ("a", account), ("o", order), ("f", fill))));
    }

    [Fact]
    public async Task IdempotencyKeys_ParallelInsertsGiveOneWinner()
    {
        var cs = await MigratedAsync();
        var account = await AccountAsync(cs);
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 20).Select(async _ =>
        {
            try
            {
                await ExecAsync(cs,
                    "INSERT INTO idempotency_keys (account_id, key, request_hash, status) VALUES (@a, 'key-1', 'h', 'in_progress')",
                    ("a", account));
                return "ok";
            }
            catch (PostgresException e)
            {
                return e.SqlState;
            }
        }));
        Assert.Equal(1, outcomes.Count(o => o == "ok"));
        Assert.Equal(19, outcomes.Count(o => o == UniqueViolation));
        // the same key for another account is a different key
        var other = await AccountAsync(cs);
        Assert.Equal(1, await ExecAsync(cs,
            "INSERT INTO idempotency_keys (account_id, key, request_hash, status) VALUES (@a, 'key-1', 'h', 'in_progress')", ("a", other)));
        // a completed key must carry its response
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => ExecAsync(cs,
            "UPDATE idempotency_keys SET status = 'completed' WHERE account_id = @a", ("a", account))));
        Assert.Equal(1, await ExecAsync(cs,
            "UPDATE idempotency_keys SET status = 'completed', response_status = 201, response_body = '{}'::jsonb, completed_at = now() WHERE account_id = @a",
            ("a", account)));
    }

    [Fact]
    public async Task Orders_StateAndShapeAreChecked()
    {
        var cs = await MigratedAsync();
        var account = await AccountAsync(cs);
        const string insert =
            "INSERT INTO orders (id, account_id, symbol, side, type, status, quantity, limit_price) VALUES (@id, @a, 'BTCUSDT', @side, @type, @status, @q, @lp)";
        Task<int> Insert(string side, string type, string status, long q, long? lp) => ExecAsync(cs, insert,
            ("id", Guid.NewGuid()), ("a", account), ("side", side), ("type", type), ("status", status), ("q", q), ("lp", lp));

        Assert.Equal(1, await Insert("buy", "limit", "open", 1, 100));
        Assert.Equal(1, await Insert("sell", "market", "filled", 1, null));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => Insert("hold", "limit", "open", 1, 100)));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => Insert("buy", "stop", "open", 1, 100)));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => Insert("buy", "limit", "pending", 1, 100)));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => Insert("buy", "limit", "open", 0, 100)));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => Insert("buy", "limit", "open", 1, null)));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => Insert("buy", "limit", "open", 1, 0)));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => Insert("buy", "market", "filled", 1, 100)));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => Insert("buy", "market", "open", 1, null)));
    }

    [Fact]
    public async Task Outbox_IsOrdered_AndUnpublishedRowsAreFindable()
    {
        var cs = await MigratedAsync();
        for (var i = 0; i < 3; i++)
        {
            await ExecAsync(cs, "INSERT INTO outbox (topic, key, payload) VALUES ('order-events', 'acc', '{\"n\":1}'::jsonb)");
        }
        Assert.Equal(3L, await ScalarAsync<long>(cs, "SELECT count(*) FROM outbox WHERE published_at IS NULL"));
        Assert.Equal("1,2,3", await ScalarAsync<string>(cs, "SELECT string_agg(id::text, ',' ORDER BY id) FROM outbox")); // publish order
        Assert.Equal(1L, await ScalarAsync<long>(cs,
            "SELECT count(*) FROM pg_indexes WHERE tablename = 'outbox' AND indexdef ILIKE '%published_at IS NULL%'"));
    }

    [Fact]
    public async Task Schema_HasNoFloatingPointOrMoneyColumns()
    {
        var cs = await MigratedAsync();
        // no column of any table is real, double precision, money, or numeric
        var bad = await ScalarAsync<long>(cs,
            "SELECT count(*) FROM information_schema.columns WHERE table_schema = 'public' AND data_type IN ('real','double precision','money','numeric')");
        Assert.Equal(0L, bad);
        // every money column named in the spec is bigint
        string[] money =
        [
            "accounts.cash_micro", "accounts.reserved_micro", "orders.quantity", "orders.limit_price", "orders.reserved_micro",
            "fills.quantity", "fills.price", "fills.notional_micro", "ledger_entries.amount_micro",
            "positions.quantity", "positions.committed_quantity", "positions.cost_basis_micro", "positions.realized_pnl_micro",
        ];
        foreach (var column in money)
        {
            var parts = column.Split('.');
            var type = await ScalarAsync<string>(cs,
                $"SELECT data_type FROM information_schema.columns WHERE table_schema = 'public' AND table_name = '{parts[0]}' AND column_name = '{parts[1]}'");
            Assert.True(type == "bigint", $"{column} is {type}");
        }
    }
}
