using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using Ledger.Tests.Accounts;
using Ledger.Tests.Orders;
using Ledger.Tests.Persistence;
using Ledger.Api.Features.Portfolio.GetHistory;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace Ledger.Tests.Portfolio;

/// <summary>
/// E8.4: GET /history, the caller's fills newest first by (filled_at, id), cursor pages. Fills come from real market orders, except the tie
/// test, which sets the rows by SQL. Every test uses fresh users, so counts stay exact.
/// </summary>
[Collection(OrdersCollection.Name)]
public class HistoryTests(PostgresFixture pg, ValkeyFixture valkey, Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly JsonSchema PageSchema = ContractFiles.Schema("contracts/openapi/ledger.yaml", "HistoryPage");
    private static readonly JsonSchema ProblemSchema = ContractFiles.Schema("contracts/openapi/common.yaml", "Problem");
    private static readonly DateTimeOffset T0 = new(2026, 1, 2, 14, 30, 0, TimeSpan.Zero);

    private Task<OrderEnv> NewAsync() => OrderEnv.CreateAsync(pg, valkey);

    // ---------------------------------------------------------------- helpers

    private static Task<Reply> HistoryAsync(OrderEnv env, Guid user, string query = "") => env.Ledger.SendAsync(HttpMethod.Get, "/history" + query, env.Ledger.TokenFor(user));

    /// <summary>Every page of the history, following nextCursor; each page is checked against HistoryPage. Fails on a loop.</summary>
    private static async Task<List<List<string>>> WalkAsync(OrderEnv env, Guid user, string query)
    {
        var pages = new List<List<string>>();
        string? cursor = null;
        do
        {
            var reply = await HistoryAsync(env, user, cursor is null ? query : query + (query.Length == 0 ? "?" : "&") + "cursor=" + Uri.EscapeDataString(cursor));
            Assert.Equal(200, reply.Status);
            Assert.True(OrderEnv.Valid(PageSchema, JsonNode.Parse(reply.Raw)!), reply.Raw);
            pages.Add(reply.Body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("fillId").GetString()!).ToList());
            cursor = reply.Body.GetProperty("nextCursor").ValueKind == JsonValueKind.Null ? null : reply.Body.GetProperty("nextCursor").GetString();
            Assert.True(pages.Count < 1000, "the walk loops");
        } while (cursor is not null);
        return pages;
    }

    /// <summary>The cursor as the spec defines it (D1), built independently of the service: base64url of `{prefix}:&lt;micros&gt;:&lt;id&gt;`.</summary>
    private static string Cursor(DateTimeOffset at, Guid id, string prefix = "h1") =>
        Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes($"{prefix}:{(at - DateTimeOffset.UnixEpoch).Ticks / 10}:{id:D}"));

    /// <summary>Places n market buys of 0.1 for the user, one after the other; returns the fill ids in the order they were made (oldest first).</summary>
    private static async Task<List<string>> BuysAsync(OrderEnv env, Guid user, int n)
    {
        var ids = new List<string>();
        for (var i = 0; i < n; i++)
        {
            env.Ledger.Time.Advance(TimeSpan.FromSeconds(1)); // E6.5 stamps fills with the clock (whole seconds): one second apart, so the order is the clock's, not the ids'
            var placed = await env.BuyAsync(user, "0.10000000");
            Assert.Equal(201, placed.Status);
            ids.Add(placed.Body.GetProperty("fill").GetProperty("id").GetString()!);
        }
        return ids;
    }

    private static Task SeedAccountAsync(OrderEnv env, Guid user) =>
        env.Ledger.ExecuteAsync("INSERT INTO accounts (id, cash_micro, reserved_micro) VALUES (@a, 100000000000, 0) ON CONFLICT DO NOTHING", ("a", user));

    /// <summary>A filled market order with its fill, by SQL, at an exact filled_at and a chosen fill id (for the tie).</summary>
    private static async Task<Guid> SeedFillAsync(OrderEnv env, Guid user, DateTimeOffset at, Guid? id = null)
    {
        var order = Guid.NewGuid();
        var fill = id ?? Guid.NewGuid();
        await env.Ledger.ExecuteAsync("""
            INSERT INTO orders (id, account_id, symbol, side, type, status, quantity, created_at, updated_at, version)
            VALUES (@o, @a, @s, 'buy', 'market', 'filled', 100000000, @t, @t, 2);
            INSERT INTO fills (id, order_id, account_id, symbol, side, quantity, price, notional_micro, slippage_bps, filled_at)
            VALUES (@f, @o, @a, @s, 'buy', 100000000, 10000000000, 100000000, 0, @t)
            """, ("o", order), ("a", user), ("s", env.Symbol), ("t", at), ("f", fill));
        return fill;
    }

    private static List<string> Expected(IEnumerable<(DateTimeOffset At, Guid Id)> rows) =>
        rows.OrderByDescending(r => r.At).ThenByDescending(r => r.Id.ToString("D"), StringComparer.Ordinal).Select(r => r.Id.ToString("D")).ToList();

    // ---------------------------------------------------------------- check 2: shape

    [Fact]
    public async Task A_buy_and_a_sell_come_back_newest_first_with_the_orders_own_fill_fields()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        var buy = await env.BuyAsync(env.Alice, "2.00000000");
        env.Ledger.Time.Advance(TimeSpan.FromSeconds(1));
        await env.SetPriceAsync("110.00000000");
        var sell = await env.SellAsync(env.Alice, "0.50000000");
        Assert.Equal(201, buy.Status);
        Assert.Equal(201, sell.Status);

        var reply = await HistoryAsync(env, env.Alice);

        Assert.Equal(200, reply.Status);
        Assert.StartsWith("application/json", reply.ContentHeaders.ContentType!.ToString());
        Assert.True(OrderEnv.Valid(PageSchema, JsonNode.Parse(reply.Raw)!), reply.Raw);
        Assert.Equal(JsonValueKind.Null, reply.Body.GetProperty("nextCursor").ValueKind);
        var items = reply.Body.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);

        // newest first: the sell, then the buy; each field equals the fill in GET /orders/{id}
        foreach (var (item, placed) in new[] { (items[0], sell), (items[1], buy) })
        {
            var order = (await env.Ledger.SendAsync(HttpMethod.Get, "/orders/" + placed.Body.GetProperty("id").GetString(), env.Ledger.TokenFor(env.Alice))).Body;
            var fill = order.GetProperty("fill");
            Assert.Equal(
                (fill.GetProperty("id").GetString(), order.GetProperty("id").GetString(), order.GetProperty("type").GetString(), order.GetProperty("symbol").GetString(), order.GetProperty("side").GetString(),
                 fill.GetProperty("price").GetString(), fill.GetProperty("quantity").GetString(), fill.GetProperty("notional").GetString(), fill.GetProperty("filledAt").GetString()),
                (item.GetProperty("fillId").GetString(), item.GetProperty("orderId").GetString(), item.GetProperty("orderType").GetString(), item.GetProperty("symbol").GetString(), item.GetProperty("side").GetString(),
                 item.GetProperty("price").GetString(), item.GetProperty("quantity").GetString(), item.GetProperty("notional").GetString(), item.GetProperty("filledAt").GetString()));
        }
        Assert.Equal("sell", items[0].GetProperty("side").GetString());
        Assert.Equal("buy", items[1].GetProperty("side").GetString());
        Assert.Equal("market", items[0].GetProperty("orderType").GetString());
        Assert.Equal(env.Symbol, items[0].GetProperty("symbol").GetString());
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z\z", items[0].GetProperty("filledAt").GetString()!);
    }

    [Fact]
    public async Task A_limit_orders_fill_reports_the_orders_type()
    {
        await using var env = await NewAsync();
        await SeedAccountAsync(env, env.Alice);
        var order = Guid.NewGuid();
        var fill = Guid.NewGuid();
        await env.Ledger.ExecuteAsync("""
            INSERT INTO orders (id, account_id, symbol, side, type, status, quantity, limit_price, created_at, updated_at, version)
            VALUES (@o, @a, @s, 'buy', 'limit', 'filled', 10000000, 6100000000000, @t, @t, 2);
            INSERT INTO fills (id, order_id, account_id, symbol, side, quantity, price, notional_micro, slippage_bps, filled_at)
            VALUES (@f, @o, @a, @s, 'buy', 10000000, 6050000000000, 6050000000, 0, @t)
            """, ("o", order), ("a", env.Alice), ("s", env.Symbol), ("t", T0), ("f", fill));

        var item = Assert.Single((await HistoryAsync(env, env.Alice)).Body.GetProperty("items").EnumerateArray());

        Assert.Equal(("limit", "60500.00000000", "0.10000000", "6050.000000", "2026-01-02T14:30:00Z", fill.ToString("D"), order.ToString("D")),
            (item.GetProperty("orderType").GetString(), item.GetProperty("price").GetString(), item.GetProperty("quantity").GetString(), item.GetProperty("notional").GetString(),
             item.GetProperty("filledAt").GetString(), item.GetProperty("fillId").GetString(), item.GetProperty("orderId").GetString()));
    }

    // ---------------------------------------------------------------- check 3: paging

    [Fact]
    public async Task Seven_fills_in_pages_of_three_cover_each_fill_once_newest_first()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        var made = await BuysAsync(env, env.Alice, 7);
        made.Reverse(); // newest first

        var pages = await WalkAsync(env, env.Alice, "?limit=3");

        Assert.Equal(new[] { 3, 3, 1 }, pages.Select(p => p.Count));
        Assert.Equal(made, pages.SelectMany(p => p).ToList());
        Assert.Equal(7, pages.SelectMany(p => p).Distinct().Count());

        // an exact last page ends with a null cursor too
        Assert.Equal(new[] { 7 }, (await WalkAsync(env, env.Alice, "?limit=7")).Select(p => p.Count));
        // no limit: up to 50
        var all = await HistoryAsync(env, env.Alice);
        Assert.Equal(7, all.Body.GetProperty("items").GetArrayLength());
        Assert.Equal(made, all.Body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("fillId").GetString()!).ToList());
    }

    [Fact]
    public async Task The_default_page_is_50_and_the_biggest_is_100()
    {
        await using var env = await NewAsync();
        await SeedAccountAsync(env, env.Alice);
        await env.Ledger.ExecuteAsync("""
            INSERT INTO orders (id, account_id, symbol, side, type, status, quantity, created_at, updated_at, version)
            SELECT ('00000000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid, @a, @s, 'buy', 'market', 'filled', 100000000, @t - n * interval '1 second', @t, 2 FROM generate_series(1, 120) n;
            INSERT INTO fills (id, order_id, account_id, symbol, side, quantity, price, notional_micro, slippage_bps, filled_at)
            SELECT ('11111111-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid, ('00000000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid, @a, @s, 'buy', 100000000, 10000000000, 100000000, 0, @t - n * interval '1 second' FROM generate_series(1, 120) n
            """, ("a", env.Alice), ("s", env.Symbol), ("t", T0));

        var first = await HistoryAsync(env, env.Alice);
        Assert.Equal(50, first.Body.GetProperty("items").GetArrayLength());
        Assert.Equal(JsonValueKind.String, first.Body.GetProperty("nextCursor").ValueKind);
        Assert.Equal(new[] { 50, 50, 20 }, (await WalkAsync(env, env.Alice, "")).Select(p => p.Count));
        Assert.Equal(new[] { 100, 20 }, (await WalkAsync(env, env.Alice, "?limit=100")).Select(p => p.Count));
    }

    // ---------------------------------------------------------------- check 4: validation

    [Theory]
    [InlineData("?limit=0", "limit")]
    [InlineData("?limit=101", "limit")]
    [InlineData("?limit=-1", "limit")]
    [InlineData("?limit=abc", "limit")]
    [InlineData("?limit=1.5", "limit")]
    [InlineData("?limit=", "limit")]
    [InlineData("?limit=+5", "limit")]
    [InlineData("?limit=99999999999999999999", "limit")]
    [InlineData("?limit=2&limit=3", "limit")]
    [InlineData("?cursor=", "cursor")]
    [InlineData("?cursor=not*base64", "cursor")]
    [InlineData("?cursor=a", "cursor")]
    [InlineData("?cursor=abc", "cursor")] // not UTF-8
    [InlineData("?cursor=a&cursor=b", "cursor")]
    [InlineData("?cursor=aDE6MDowMDAwMDAwMC0wMDAwLTAwMDAtMDAwMC0wMDAwMDAwMDAwMDA=", "cursor")] // "h1:0:<uuid>", padded
    [InlineData("?cursor=aDE6MDowMDAwMDAwMC0wMDAwLTAwMDAtMDAwMC0wMDAwMDAwMDAwMDAK", "cursor")] // a trailing newline
    [InlineData("?cursor=djE6MDowMDAwMDAwMC0wMDAwLTAwMDAtMDAwMC0wMDAwMDAwMDAwMDA", "cursor")] // an E6.7 orders cursor: "v1:0:<uuid>"
    [InlineData("?cursor=aDE6MTIzOm5vdC1hLXV1aWQ", "cursor")] // "h1:123:not-a-uuid"
    public async Task A_bad_parameter_is_a_400_naming_it(string query, string field)
    {
        await using var env = await NewAsync();
        var reply = await HistoryAsync(env, env.Alice, query);

        Assert.Equal(400, reply.Status);
        Assert.Equal("urn:pptrade:problem:validation", reply.Body.GetProperty("type").GetString());
        Assert.True(reply.Body.GetProperty("errors").TryGetProperty(field, out _), reply.Raw);
        Assert.True(OrderEnv.Valid(ProblemSchema, JsonNode.Parse(reply.Raw)!), reply.Raw);
    }

    [Fact]
    public async Task A_cursor_of_513_characters_is_refused_a_good_one_is_not_and_unknown_parameters_are_ignored()
    {
        await using var env = await NewAsync();
        await SeedAccountAsync(env, env.Alice);
        await SeedFillAsync(env, env.Alice, T0);

        var longCursor = await HistoryAsync(env, env.Alice, "?cursor=" + new string('A', 513));
        Assert.Equal(400, longCursor.Status);
        Assert.True(longCursor.Body.GetProperty("errors").TryGetProperty("cursor", out _));
        Assert.True(OrderEnv.Valid(ProblemSchema, JsonNode.Parse(longCursor.Raw)!), longCursor.Raw);

        var good = await HistoryAsync(env, env.Alice, "?cursor=" + Uri.EscapeDataString(Cursor(T0.AddYears(50), Guid.Empty)));
        Assert.Equal(200, good.Status);
        Assert.Equal(1, good.Body.GetProperty("items").GetArrayLength());

        var unknown = await HistoryAsync(env, env.Alice, "?foo=bar&account=" + env.Bob);
        Assert.Equal(200, unknown.Status);
        Assert.Equal(1, unknown.Body.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task A_history_cursor_is_a_400_on_the_orders_list()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        await BuysAsync(env, env.Alice, 2);
        var cursor = (await HistoryAsync(env, env.Alice, "?limit=1")).Body.GetProperty("nextCursor").GetString()!;

        var reply = await env.Ledger.SendAsync(HttpMethod.Get, "/orders?cursor=" + Uri.EscapeDataString(cursor), env.Ledger.TokenFor(env.Alice));

        Assert.Equal(400, reply.Status);
        Assert.True(reply.Body.GetProperty("errors").TryGetProperty("cursor", out _));
    }

    // ---------------------------------------------------------------- check 5: ties

    [Fact]
    public async Task Two_fills_with_the_same_filled_at_are_each_returned_once_in_id_descending_order()
    {
        await using var env = await NewAsync();
        await SeedAccountAsync(env, env.Alice);
        var low = await SeedFillAsync(env, env.Alice, T0, Guid.Parse("00000000-0000-0000-0000-00000000000a"));
        var high = await SeedFillAsync(env, env.Alice, T0, Guid.Parse("00000000-0000-0000-0000-00000000000b"));

        var pages = await WalkAsync(env, env.Alice, "?limit=1");

        Assert.Equal(new[] { 1, 1 }, pages.Select(p => p.Count));
        Assert.Equal(new[] { high.ToString("D"), low.ToString("D") }, pages.SelectMany(p => p).ToArray());
    }

    [Fact]
    public async Task Five_ties_and_microsecond_differences_page_without_a_skip_or_a_repeat()
    {
        await using var env = await NewAsync();
        await SeedAccountAsync(env, env.Alice);
        var rows = new List<(DateTimeOffset, Guid)>();
        foreach (var at in new[] { T0, T0, T0, T0, T0, T0.AddTicks(10), T0.AddTicks(20), T0.AddSeconds(-5) }) // five ties, then neighbours a microsecond apart
            rows.Add((at, await SeedFillAsync(env, env.Alice, at)));

        foreach (var limit in new[] { 1, 2, 3 })
        {
            var pages = await WalkAsync(env, env.Alice, "?limit=" + limit);
            Assert.Equal(Expected(rows), pages.SelectMany(p => p).ToList());
        }
    }

    // ---------------------------------------------------------------- check 6: ownership

    [Fact]
    public async Task Alice_sees_only_her_fills_whatever_Bob_does_or_whatever_cursor_she_holds()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        var alice = await BuysAsync(env, env.Alice, 3);
        var bob = await BuysAsync(env, env.Bob, 4);
        var aliceNewestFirst = alice.AsEnumerable().Reverse().ToList();

        var before = await WalkAsync(env, env.Alice, "?limit=2");
        Assert.Equal(aliceNewestFirst, before.SelectMany(p => p).ToList());
        var bobPages = await WalkAsync(env, env.Bob, "?limit=3");
        Assert.Equal(bob.AsEnumerable().Reverse().ToList(), bobPages.SelectMany(p => p).ToList());

        // Bob's own cursor, handed to Alice: only a position in her list
        var bobCursor = (await HistoryAsync(env, env.Bob, "?limit=1")).Body.GetProperty("nextCursor").GetString()!;
        var withBobs = await HistoryAsync(env, env.Alice, "?limit=100&cursor=" + Uri.EscapeDataString(bobCursor));
        Assert.Equal(200, withBobs.Status);
        foreach (var b in bob) Assert.DoesNotContain(b, withBobs.Raw);
        Assert.All(withBobs.Body.GetProperty("items").EnumerateArray(), i => Assert.Contains(i.GetProperty("fillId").GetString()!, alice));

        // a forged cursor from the far future: everything of Alice's, nothing of Bob's
        var future = await HistoryAsync(env, env.Alice, "?limit=100&cursor=" + Uri.EscapeDataString(Cursor(T0.AddYears(50), Guid.Empty)));
        Assert.Equal(aliceNewestFirst, future.Body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("fillId").GetString()!).ToList());
        foreach (var b in bob) Assert.DoesNotContain(b, future.Raw);

        // more trades by Bob change nothing in Alice's pages
        await BuysAsync(env, env.Bob, 3);
        var after = await WalkAsync(env, env.Alice, "?limit=2");
        Assert.Equal(before, after);
    }

    // ---------------------------------------------------------------- check 7: empty and no account

    [Fact]
    public async Task A_user_with_no_account_or_no_fills_gets_an_empty_page_and_no_account_is_created()
    {
        await using var env = await NewAsync();
        var carol = Guid.NewGuid();
        await SeedAccountAsync(env, env.Bob);

        var none = await HistoryAsync(env, carol);
        Assert.Equal(200, none.Status);
        Assert.Equal("{\"items\":[],\"nextCursor\":null}", JsonNode.Parse(none.Raw)!.ToJsonString());
        Assert.True(OrderEnv.Valid(PageSchema, JsonNode.Parse(none.Raw)!), none.Raw);
        Assert.Equal(0L, await env.Ledger.ScalarAsync<long>("SELECT count(*) FROM accounts WHERE id = @a", ("a", carol)));
        // a cursor does not change it
        Assert.Equal(200, (await HistoryAsync(env, carol, "?cursor=" + Uri.EscapeDataString(Cursor(T0, Guid.Empty)))).Status);
        Assert.Equal(0L, await env.Ledger.ScalarAsync<long>("SELECT count(*) FROM accounts WHERE id = @a", ("a", carol)));

        var empty = await HistoryAsync(env, env.Bob);
        Assert.Equal(200, empty.Status);
        Assert.Equal("{\"items\":[],\"nextCursor\":null}", JsonNode.Parse(empty.Raw)!.ToJsonString());
        Assert.Equal(1L, await env.Ledger.ScalarAsync<long>("SELECT count(*) FROM accounts WHERE id = @a", ("a", env.Bob)));
    }

    [Fact]
    public async Task Reading_the_history_writes_nothing()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        await BuysAsync(env, env.Alice, 2);
        var before = await env.SnapshotAsync();

        Assert.Equal(200, (await HistoryAsync(env, env.Alice, "?limit=1")).Status);
        Assert.Equal(200, (await HistoryAsync(env, Guid.NewGuid())).Status);

        Assert.Equal(before, await env.SnapshotAsync());
    }

    // ---------------------------------------------------------------- check 8: auth

    [Fact]
    public async Task A_token_is_needed_and_no_permission()
    {
        await using var env = await NewAsync();
        await SeedAccountAsync(env, env.Alice);
        await SeedFillAsync(env, env.Alice, T0);

        Assert.Equal(401, (await env.Ledger.SendAsync(HttpMethod.Get, "/history")).Status);
        Assert.Equal(401, (await env.Ledger.SendAsync(HttpMethod.Get, "/history", env.Ledger.TokenFor(env.Alice, TimeSpan.FromMinutes(-5)))).Status);
        Assert.Equal(401, (await env.Ledger.SendAsync(HttpMethod.Get, "/history", Tokens.Mint(new TestKey("k2"), env.Alice, env.Ledger.Time.GetUtcNow()))).Status);
        // a valid token with no permission at all reads fine
        var none = Tokens.Mint(env.Ledger.Key, env.Alice, env.Ledger.Time.GetUtcNow(), perms: []);
        var ok = await env.Ledger.SendAsync(HttpMethod.Get, "/history", none);
        Assert.Equal(200, ok.Status);
        Assert.Equal(1, ok.Body.GetProperty("items").GetArrayLength());
    }

    // ---------------------------------------------------------------- D4: the plan (no migration; recorded in the WP's Result)

    [Fact]
    public async Task The_page_query_narrows_to_the_account_with_an_index_and_never_scans_the_whole_fills_table()
    {
        await using var env = await NewAsync();
        await env.Ledger.ExecuteAsync("""
            INSERT INTO accounts (id, cash_micro) SELECT ('00000000-0000-0000-0000-' || lpad(a::text, 12, '0'))::uuid, 1 FROM generate_series(1, 50) a;
            INSERT INTO orders (id, account_id, symbol, side, type, status, quantity, created_at, updated_at, version)
            SELECT ('00000000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid, ('00000000-0000-0000-0000-' || lpad((n % 50 + 1)::text, 12, '0'))::uuid, 'BTCUSDT', 'buy', 'market', 'filled', 100000000, @t - n * interval '1 second', @t, 2
            FROM generate_series(1, 20000) n;
            INSERT INTO fills (id, order_id, account_id, symbol, side, quantity, price, notional_micro, slippage_bps, filled_at)
            SELECT gen_random_uuid(), ('00000000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid, ('00000000-0000-0000-0000-' || lpad((n % 50 + 1)::text, 12, '0'))::uuid, 'BTCUSDT', 'buy', 100000000, 10000000000, 100000000, 0, @t - n * interval '1 second'
            FROM generate_series(1, 20000) n;
            ANALYZE orders; ANALYZE fills;
            """, ("t", T0));
        var account = Guid.Parse("00000000-0000-0000-0000-000000000007");

        foreach (var cursor in new[] { false, true })
        {
            await using var c = new NpgsqlConnection(env.Ledger.ConnectionString);
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand("EXPLAIN " + GetHistoryEndpoint.Sql(cursor), c);
            foreach (var p in GetHistoryEndpoint.Parameters(account, cursor ? (T0.AddHours(-1), Guid.Empty) : null, 51)) cmd.Parameters.Add(p);
            var plan = new StringBuilder();
            await using (var r = await cmd.ExecuteReaderAsync())
                while (await r.ReadAsync()) plan.AppendLine(r.GetString(0));

            output.WriteLine($"PLAN cursor={cursor}\n{plan}");
            Assert.True(plan.ToString().Contains("IX_fills_account_id") && !plan.ToString().Contains("Seq Scan on fills"), $"cursor={cursor}\n{plan}");
        }
    }
}
