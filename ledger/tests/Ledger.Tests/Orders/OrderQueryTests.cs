using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using Ledger.Tests.Accounts;
using Ledger.Tests.Persistence;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace Ledger.Tests.Orders;

/// <summary>
/// E6.7: GET /orders/{id} and GET /orders, against a real PostgreSQL. The point of the WP is ownership: no request may read, count or detect another
/// user's order. Rows other than market fills are set up by SQL (limit orders, cancels and rejections are later WPs).
/// </summary>
[Collection(OrdersCollection.Name)]
public class OrderQueryTests(PostgresFixture pg, ValkeyFixture valkey)
{
    private static readonly JsonSchema OrderSchema = ContractFiles.Schema("contracts/openapi/ledger.yaml", "Order");
    private static readonly JsonSchema PageSchema = ContractFiles.Schema("contracts/openapi/ledger.yaml", "OrderPage");
    private static readonly DateTimeOffset T0 = new(2026, 1, 2, 14, 30, 0, TimeSpan.Zero);

    private Task<OrderEnv> NewAsync() => OrderEnv.CreateAsync(pg, valkey);

    // ---------------------------------------------------------------- helpers

    /// <summary>A read token: a valid token WITHOUT orders:write (reads need no permission).</summary>
    private static string ReadToken(OrderEnv env, Guid user) => env.Ledger.TokenFor(user);

    private static Task<Reply> GetAsync(OrderEnv env, Guid user, string id) => env.Ledger.SendAsync(HttpMethod.Get, "/orders/" + id, ReadToken(env, user));

    private static Task<Reply> ListAsync(OrderEnv env, Guid user, string query = "") => env.Ledger.SendAsync(HttpMethod.Get, "/orders" + query, ReadToken(env, user));

    /// <summary>Every page of a list, following nextCursor; fails on a loop.</summary>
    private static async Task<List<List<string>>> WalkAsync(OrderEnv env, Guid user, string query)
    {
        var pages = new List<List<string>>();
        string? cursor = null;
        do
        {
            var reply = await ListAsync(env, user, cursor is null ? query : query + (query.Length == 0 ? "?" : "&") + "cursor=" + Uri.EscapeDataString(cursor));
            Assert.Equal(200, reply.Status);
            Assert.True(OrderEnv.Valid(PageSchema, JsonNode.Parse(reply.Raw)!), reply.Raw);
            pages.Add(reply.Body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!).ToList());
            cursor = reply.Body.GetProperty("nextCursor").ValueKind == JsonValueKind.Null ? null : reply.Body.GetProperty("nextCursor").GetString();
            Assert.True(pages.Count < 1000, "the walk loops");
        } while (cursor is not null);
        return pages;
    }

    private static Task SeedAccountAsync(OrderEnv env, Guid user, long cash = 100_000_000_000, long reserved = 0) =>
        env.Ledger.ExecuteAsync("INSERT INTO accounts (id, cash_micro, reserved_micro) VALUES (@a, @c, @r) ON CONFLICT DO NOTHING", ("a", user), ("c", cash), ("r", reserved));

    private static async Task<Guid> SeedOrderAsync(OrderEnv env, Guid user, DateTimeOffset created, string type = "market", string side = "buy", string status = "filled",
        long quantity = 100_000_000, long? limit = null, long reserved = 0, long version = 2, Guid? id = null, string? symbol = null)
    {
        var orderId = id ?? Guid.NewGuid();
        await using var c = new NpgsqlConnection(env.Ledger.ConnectionString);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO orders (id, account_id, symbol, side, type, status, quantity, limit_price, reserved_micro, created_at, updated_at, version)
            VALUES (@id, @a, @s, @side, @type, @status, @q, @l, @r, @t, @u, @v)
            """, c);
        cmd.Parameters.AddWithValue("id", orderId);
        cmd.Parameters.AddWithValue("a", user);
        cmd.Parameters.AddWithValue("s", symbol ?? env.Symbol);
        cmd.Parameters.AddWithValue("side", side);
        cmd.Parameters.AddWithValue("type", type);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddWithValue("q", quantity);
        cmd.Parameters.Add(new NpgsqlParameter<long?>("l", limit) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint });
        cmd.Parameters.AddWithValue("r", reserved);
        cmd.Parameters.AddWithValue("t", created);
        cmd.Parameters.AddWithValue("u", created.AddMinutes(1));
        cmd.Parameters.AddWithValue("v", version);
        await cmd.ExecuteNonQueryAsync();
        return orderId;
    }

    private static async Task<Guid> SeedFillAsync(OrderEnv env, Guid user, Guid order, string side, long quantity, long price, long notional, short slippage, DateTimeOffset at, string? symbol = null)
    {
        var fillId = Guid.NewGuid();
        await env.Ledger.ExecuteAsync("""
            INSERT INTO fills (id, order_id, account_id, symbol, side, quantity, price, notional_micro, slippage_bps, filled_at)
            VALUES (@id, @o, @a, @s, @side, @q, @p, @n, @b, @t)
            """, ("id", fillId), ("o", order), ("a", user), ("s", symbol ?? env.Symbol), ("side", side), ("q", quantity), ("p", price), ("n", notional), ("b", slippage), ("t", at));
        return fillId;
    }

    /// <summary>The cursor as the spec defines it (D2), built independently of the service: base64url of `v1:&lt;micros&gt;:&lt;id&gt;`.</summary>
    private static string Cursor(DateTimeOffset at, Guid id) =>
        Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes($"v1:{(at - DateTimeOffset.UnixEpoch).Ticks / 10}:{id:D}"));

    /// <summary>Problem bodies may carry a per-request trace id; everything else must be identical.</summary>
    private static string WithoutTrace(string raw)
    {
        var node = JsonNode.Parse(raw)!.AsObject();
        node.Remove("traceId");
        return node.ToJsonString();
    }

    private static List<string> Expected(IEnumerable<(DateTimeOffset At, Guid Id)> rows) =>
        rows.OrderByDescending(r => r.At).ThenByDescending(r => r.Id.ToString("D"), StringComparer.Ordinal).Select(r => r.Id.ToString("D")).ToList();

    private static async Task<string> TableCountsAsync(OrderEnv env) => string.Join(",", await Task.WhenAll(
        new[] { "accounts", "orders", "fills", "ledger_entries", "positions", "outbox", "idempotency_keys" }.Select(async t => t + "=" + await env.CountAsync(t))));

    // ---------------------------------------------------------------- 2. get own order

    [Fact]
    public async Task Get_returns_exactly_the_body_the_order_was_placed_with()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        var placed = await env.BuyAsync(env.Alice, "2.00000000");
        Assert.Equal(201, placed.Status);

        var got = await GetAsync(env, env.Alice, placed.Body.GetProperty("id").GetString()!);

        Assert.Equal(200, got.Status);
        Assert.StartsWith("application/json", got.ContentHeaders.ContentType!.ToString());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(placed.Raw), JsonNode.Parse(got.Raw)), placed.Raw + "\n" + got.Raw);
        Assert.True(OrderEnv.Valid(OrderSchema, JsonNode.Parse(got.Raw)!), got.Raw);
    }

    [Fact]
    public async Task A_sell_reads_back_the_same_as_it_was_placed_too()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("33.33333333");
        Assert.Equal(201, (await env.BuyAsync(env.Alice, "3.00000000")).Status);
        var placed = await env.SellAsync(env.Alice, "1.50000000");
        Assert.Equal(201, placed.Status);

        var got = await GetAsync(env, env.Alice, placed.Body.GetProperty("id").GetString()!);

        Assert.Equal(200, got.Status);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(placed.Raw), JsonNode.Parse(got.Raw)), placed.Raw + "\n" + got.Raw);
    }

    // ---------------------------------------------------------------- 3. the other statuses (rows by SQL)

    [Fact]
    public async Task Open_cancelled_rejected_and_limit_filled_orders_map_as_the_contract_says()
    {
        await using var env = await NewAsync();
        await SeedAccountAsync(env, env.Alice, reserved: 6_000_000_000);
        var openBuy = await SeedOrderAsync(env, env.Alice, T0, type: "limit", side: "buy", status: "open", quantity: 10_000_000, limit: 6_000_000_000_000, reserved: 6_000_000_000, version: 1);
        var openSell = await SeedOrderAsync(env, env.Alice, T0.AddSeconds(1), type: "limit", side: "sell", status: "open", quantity: 10_000_000, limit: 7_000_000_000_000, version: 1);
        var cancelled = await SeedOrderAsync(env, env.Alice, T0.AddSeconds(2), type: "limit", side: "buy", status: "cancelled", quantity: 10_000_000, limit: 5_000_000_000_000, version: 2);
        var rejected = await SeedOrderAsync(env, env.Alice, T0.AddSeconds(3), type: "market", side: "sell", status: "rejected", quantity: 10_000_000, version: 2);
        var limitFilled = await SeedOrderAsync(env, env.Alice, T0.AddSeconds(4), type: "limit", side: "buy", status: "filled", quantity: 10_000_000, limit: 6_100_000_000_000, version: 2);
        var fillId = await SeedFillAsync(env, env.Alice, limitFilled, "buy", 10_000_000, 6_050_000_000_000, 6_050_000_000, 0, T0.AddSeconds(9));

        var b = (await GetAsync(env, env.Alice, openBuy.ToString())).Body;
        Assert.Equal(("limit", "buy", "open", "0.10000000", "60000.00000000", "6000.000000", JsonValueKind.Null, JsonValueKind.Null, 1),
            (b.GetProperty("type").GetString(), b.GetProperty("side").GetString(), b.GetProperty("status").GetString(), b.GetProperty("quantity").GetString(),
             b.GetProperty("limitPrice").GetString(), b.GetProperty("reservedCash").GetString(), b.GetProperty("reservedQuantity").ValueKind, b.GetProperty("fill").ValueKind,
             b.GetProperty("orderVersion").GetInt32()));
        Assert.Equal("2026-01-02T14:30:00Z", b.GetProperty("createdAt").GetString());
        Assert.Equal("2026-01-02T14:31:00Z", b.GetProperty("updatedAt").GetString());

        var s = (await GetAsync(env, env.Alice, openSell.ToString())).Body;
        Assert.Equal(JsonValueKind.Null, s.GetProperty("reservedCash").ValueKind);
        Assert.Equal("0.10000000", s.GetProperty("reservedQuantity").GetString()); // the whole quantity is committed (D4)
        Assert.Equal("70000.00000000", s.GetProperty("limitPrice").GetString());

        var c = (await GetAsync(env, env.Alice, cancelled.ToString())).Body;
        Assert.Equal("cancelled", c.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, c.GetProperty("reservedCash").ValueKind);
        Assert.Equal(JsonValueKind.Null, c.GetProperty("reservedQuantity").ValueKind);
        Assert.Equal(JsonValueKind.Null, c.GetProperty("fill").ValueKind);

        var r = (await GetAsync(env, env.Alice, rejected.ToString())).Body;
        Assert.Equal("rejected", r.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, r.GetProperty("rejectReason").ValueKind); // D4
        Assert.Equal(JsonValueKind.Null, r.GetProperty("limitPrice").ValueKind);

        var f = (await GetAsync(env, env.Alice, limitFilled.ToString())).Body;
        Assert.Equal(JsonValueKind.Null, f.GetProperty("reservedCash").ValueKind); // reserved_micro is 0, never "0.000000"
        var fill = f.GetProperty("fill");
        Assert.Equal((fillId.ToString("D"), "60500.00000000", "0.10000000", "6050.000000", 0, "2026-01-02T14:30:09Z"),
            (fill.GetProperty("id").GetString(), fill.GetProperty("price").GetString(), fill.GetProperty("quantity").GetString(), fill.GetProperty("notional").GetString(),
             fill.GetProperty("slippageBps").GetInt32(), fill.GetProperty("filledAt").GetString()));

        foreach (var id in new[] { openBuy, openSell, cancelled, rejected, limitFilled })
        {
            var reply = await GetAsync(env, env.Alice, id.ToString());
            Assert.Equal(200, reply.Status);
            Assert.True(OrderEnv.Valid(OrderSchema, JsonNode.Parse(reply.Raw)!), reply.Raw);
        }
    }

    // ---------------------------------------------------------------- 4. ownership, one order

    [Fact]
    public async Task Another_users_order_is_the_same_404_as_an_order_that_does_not_exist()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        var placed = await env.BuyAsync(env.Alice, "1.00000000");
        var aliceOrder = placed.Body.GetProperty("id").GetString()!;
        await SeedAccountAsync(env, env.Bob);

        var foreign = await GetAsync(env, env.Bob, aliceOrder);
        var missing = await GetAsync(env, env.Bob, Guid.NewGuid().ToString());
        var malformed = await GetAsync(env, env.Bob, "not-a-uuid");
        var upper = await GetAsync(env, env.Bob, aliceOrder.ToUpperInvariant());

        foreach (var reply in new[] { foreign, missing, malformed, upper })
        {
            Assert.Equal(404, reply.Status);
            Assert.Equal("urn:pptrade:problem:not-found", reply.Body.GetProperty("type").GetString());
            Assert.DoesNotContain(aliceOrder, reply.Raw, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(WithoutTrace(missing.Raw), WithoutTrace(foreign.Raw));
        Assert.Equal(WithoutTrace(missing.Raw), WithoutTrace(malformed.Raw));
        Assert.Equal(WithoutTrace(missing.Raw), WithoutTrace(upper.Raw));
        Assert.Equal(200, (await GetAsync(env, env.Alice, aliceOrder)).Status); // and it does exist, for its owner
        Assert.Equal(404, (await GetAsync(env, env.Alice, "%20" + aliceOrder)).Status); // one spelling only
    }

    [Fact]
    public async Task A_token_for_another_user_never_reads_the_order_even_with_write_permission()
    {
        await using var env = await NewAsync();
        await SeedAccountAsync(env, env.Alice);
        var order = await SeedOrderAsync(env, env.Alice, T0);

        var withWrite = await env.Ledger.SendAsync(HttpMethod.Get, "/orders/" + order, env.Token(env.Bob, "orders:write", "replay:control"));
        var tampered = await env.Ledger.SendAsync(HttpMethod.Get, "/orders/" + order, Tokens.Tamper(ReadToken(env, env.Bob), env.Alice));

        Assert.Equal(404, withWrite.Status);
        Assert.Equal(401, tampered.Status);
    }

    // ---------------------------------------------------------------- 5. ownership, the list

    [Fact]
    public async Task A_list_only_ever_holds_the_callers_orders_whatever_the_cursor()
    {
        await using var env = await NewAsync();
        await SeedAccountAsync(env, env.Alice);
        await SeedAccountAsync(env, env.Bob);
        var alice = new List<(DateTimeOffset, Guid)>();
        var bob = new List<(DateTimeOffset, Guid)>();
        for (var i = 0; i < 5; i++)
        {
            alice.Add((T0.AddSeconds(i * 2), await SeedOrderAsync(env, env.Alice, T0.AddSeconds(i * 2))));
            bob.Add((T0.AddSeconds(i * 2 + 1), await SeedOrderAsync(env, env.Bob, T0.AddSeconds(i * 2 + 1))));
        }
        var aliceIds = alice.Select(a => a.Item2.ToString("D")).ToHashSet();

        var pages = await WalkAsync(env, env.Alice, "?limit=2");
        Assert.Equal(Expected(alice), pages.SelectMany(p => p).ToList());

        // Bob's own cursor, handed to Alice: it is only a position, and Alice still sees only her orders
        var bobFirst = await ListAsync(env, env.Bob, "?limit=2");
        var bobCursor = bobFirst.Body.GetProperty("nextCursor").GetString()!;
        var withBobs = await ListAsync(env, env.Alice, "?limit=100&cursor=" + Uri.EscapeDataString(bobCursor));
        Assert.Equal(200, withBobs.Status);
        Assert.All(withBobs.Body.GetProperty("items").EnumerateArray(), i => Assert.Contains(i.GetProperty("id").GetString()!, aliceIds));

        // a forged cursor pointing right at one of Bob's orders, and one from the far future
        foreach (var forged in new[] { Cursor(bob[4].Item1, bob[4].Item2), Cursor(T0.AddYears(50), Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff")) })
        {
            var reply = await ListAsync(env, env.Alice, "?cursor=" + Uri.EscapeDataString(forged));
            Assert.Equal(200, reply.Status);
            Assert.All(reply.Body.GetProperty("items").EnumerateArray(), i => Assert.Contains(i.GetProperty("id").GetString()!, aliceIds));
            foreach (var (_, b) in bob) Assert.DoesNotContain(b.ToString("D"), reply.Raw);
        }
        var filtered = await ListAsync(env, env.Alice, "?status=filled&limit=100&cursor=" + Uri.EscapeDataString(Cursor(T0.AddYears(50), Guid.Empty)));
        Assert.Equal(Expected(alice), filtered.Body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!).ToList());
        var future = await ListAsync(env, env.Alice, "?cursor=" + Uri.EscapeDataString(Cursor(T0.AddYears(50), Guid.Empty)));
        Assert.Equal(5, future.Body.GetProperty("items").GetArrayLength());
    }

    // ---------------------------------------------------------------- 6. auth

    [Fact]
    public async Task Both_reads_need_a_valid_token_and_no_permission()
    {
        await using var env = await NewAsync();
        await SeedAccountAsync(env, env.Alice);
        var order = (await SeedOrderAsync(env, env.Alice, T0)).ToString();
        var other = new TestKey("k2");

        foreach (var path in new[] { "/orders", "/orders/" + order })
        {
            Assert.Equal(401, (await env.Ledger.SendAsync(HttpMethod.Get, path)).Status);
            Assert.Equal(401, (await env.Ledger.SendAsync(HttpMethod.Get, path, env.Ledger.TokenFor(env.Alice, TimeSpan.FromMinutes(-5)))).Status);
            Assert.Equal(401, (await env.Ledger.SendAsync(HttpMethod.Get, path, Tokens.Mint(other, env.Alice, env.Ledger.Time.GetUtcNow()))).Status);
            Assert.Equal(401, (await env.Ledger.SendAsync(HttpMethod.Get, path, Tokens.MintNone(env.Ledger.Key, env.Alice, env.Ledger.Time.GetUtcNow()))).Status);

            using var twice = new HttpRequestMessage(HttpMethod.Get, path);
            twice.Headers.TryAddWithoutValidation("Authorization", new[] { "Bearer " + ReadToken(env, env.Alice), "Bearer " + ReadToken(env, env.Alice) });
            Assert.Equal(401, (int)(await env.Ledger.Client.SendAsync(twice)).StatusCode);

            // a valid token with no permission at all reads fine
            var none = Tokens.Mint(env.Ledger.Key, env.Alice, env.Ledger.Time.GetUtcNow(), perms: []);
            Assert.Equal(200, (await env.Ledger.SendAsync(HttpMethod.Get, path, none)).Status);
        }
    }

    // ---------------------------------------------------------------- 7. paging

    [Fact]
    public async Task Pages_cover_every_order_once_newest_first_even_within_one_second()
    {
        await using var env = await NewAsync();
        await SeedAccountAsync(env, env.Alice);
        var rows = new List<(DateTimeOffset, Guid)>();
        foreach (var at in new[] { T0, T0, T0, T0.AddSeconds(1), T0.AddSeconds(1), T0.AddSeconds(-5), T0.AddTicks(1230) }) // three and two in the same second, one with microseconds
            rows.Add((at, await SeedOrderAsync(env, env.Alice, at)));

        var pages = await WalkAsync(env, env.Alice, "?limit=3");

        Assert.Equal(new[] { 3, 3, 1 }, pages.Select(p => p.Count));
        Assert.Equal(Expected(rows), pages.SelectMany(p => p).ToList());
    }

    [Fact]
    public async Task A_page_edge_inside_one_second_neither_skips_nor_repeats()
    {
        await using var env = await NewAsync();
        await SeedAccountAsync(env, env.Alice);
        var rows = new List<(DateTimeOffset, Guid)>();
        for (var i = 0; i < 5; i++) rows.Add((T0, await SeedOrderAsync(env, env.Alice, T0))); // five orders with the very same created_at

        var pages = await WalkAsync(env, env.Alice, "?limit=2");

        Assert.Equal(new[] { 2, 2, 1 }, pages.Select(p => p.Count));
        Assert.Equal(Expected(rows), pages.SelectMany(p => p).ToList());
    }

    [Fact]
    public async Task An_exact_last_page_ends_with_a_null_cursor_and_an_empty_account_lists_nothing()
    {
        await using var env = await NewAsync();
        await SeedAccountAsync(env, env.Alice);
        await SeedAccountAsync(env, env.Bob);
        for (var i = 0; i < 4; i++) await SeedOrderAsync(env, env.Alice, T0.AddSeconds(i));

        var pages = await WalkAsync(env, env.Alice, "?limit=2");
        Assert.Equal(new[] { 2, 2 }, pages.Select(p => p.Count));

        var empty = await ListAsync(env, env.Bob);
        Assert.Equal(200, empty.Status);
        Assert.Equal("{\"items\":[],\"nextCursor\":null}", JsonNode.Parse(empty.Raw)!.ToJsonString());
    }

    // ---------------------------------------------------------------- 8. status filter

    [Fact]
    public async Task The_status_filter_returns_only_that_status_and_pages_within_it()
    {
        await using var env = await NewAsync();
        await SeedAccountAsync(env, env.Alice);
        var filled = new List<(DateTimeOffset, Guid)>();
        for (var i = 0; i < 9; i++)
        {
            var at = T0.AddSeconds(i);
            if (i % 3 == 0) await SeedOrderAsync(env, env.Alice, at, type: "limit", status: "cancelled", limit: 100_000_000);
            else filled.Add((at, await SeedOrderAsync(env, env.Alice, at)));
        }

        var pages = await WalkAsync(env, env.Alice, "?status=filled&limit=2");
        Assert.Equal(Expected(filled), pages.SelectMany(p => p).ToList());

        var open = await ListAsync(env, env.Alice, "?status=open");
        Assert.Equal(200, open.Status);
        Assert.Equal(0, open.Body.GetProperty("items").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, open.Body.GetProperty("nextCursor").ValueKind);

        var cancelled = await ListAsync(env, env.Alice, "?status=cancelled");
        Assert.All(cancelled.Body.GetProperty("items").EnumerateArray(), i => Assert.Equal("cancelled", i.GetProperty("status").GetString()));
        Assert.Equal(3, cancelled.Body.GetProperty("items").GetArrayLength());
    }

    // ---------------------------------------------------------------- 9. validation

    [Theory]
    [InlineData("?status=pending", "status")]
    [InlineData("?status=FILLED", "status")]
    [InlineData("?status=", "status")]
    [InlineData("?limit=0", "limit")]
    [InlineData("?limit=101", "limit")]
    [InlineData("?limit=-1", "limit")]
    [InlineData("?limit=abc", "limit")]
    [InlineData("?limit=1.5", "limit")]
    [InlineData("?limit=", "limit")]
    [InlineData("?limit=+5", "limit")]
    [InlineData("?limit=99999999999999999999", "limit")]
    [InlineData("?limit=2&limit=3", "limit")]
    [InlineData("?status=open&status=filled", "status")]
    [InlineData("?cursor=", "cursor")]
    [InlineData("?cursor=not*base64", "cursor")]
    [InlineData("?cursor=djI6MTox", "cursor")] // "v2:1:1"
    [InlineData("?cursor=djE6MTIzOm5vdC1hLXV1aWQ", "cursor")] // "v1:123:not-a-uuid"
    [InlineData("?cursor=djE6LTE6MDAwMDAwMDAtMDAwMC0wMDAwLTAwMDAtMDAwMDAwMDAwMDAw", "cursor")] // "v1:-1:<uuid>"
    [InlineData("?cursor=a&cursor=b", "cursor")]
    [InlineData("?cursor=a", "cursor")]
    [InlineData("?cursor=AB", "cursor")]
    [InlineData("?cursor=abc", "cursor")] // not UTF-8
    [InlineData("?cursor=djE6OTk5OTk5OTk5OTk5OTk5OTk5OTowMDAwMDAwMC0wMDAwLTAwMDAtMDAwMC0wMDAwMDAwMDAwMDA", "cursor")] // "v1:9999999999999999999:<uuid>", past long
    [InlineData("?cursor=djE6MDowMDAwMDAwMC0wMDAwLTAwMDAtMDAwMC0wMDAwMDAwMDAwMDA=", "cursor")] // padded
    [InlineData("?cursor=djE6MDowMDAwMDAwMC0wMDAwLTAwMDAtMDAwMC0wMDAwMDAwMDAwMDAK", "cursor")] // a trailing newline
    public async Task A_bad_parameter_is_a_400_naming_it(string query, string field)
    {
        await using var env = await NewAsync();
        var reply = await ListAsync(env, env.Alice, query);

        Assert.Equal(400, reply.Status);
        Assert.Equal("urn:pptrade:problem:validation", reply.Body.GetProperty("type").GetString());
        Assert.True(reply.Body.GetProperty("errors").TryGetProperty(field, out _), reply.Raw);
    }

    [Fact]
    public async Task A_cursor_over_512_characters_is_refused_and_unknown_parameters_are_ignored()
    {
        await using var env = await NewAsync();
        await SeedAccountAsync(env, env.Alice);
        await SeedOrderAsync(env, env.Alice, T0);

        var longCursor = await ListAsync(env, env.Alice, "?cursor=" + new string('A', 513));
        Assert.Equal(400, longCursor.Status);
        Assert.True(longCursor.Body.GetProperty("errors").TryGetProperty("cursor", out _));

        var unknown = await ListAsync(env, env.Alice, "?foo=bar&account=" + env.Bob);
        Assert.Equal(200, unknown.Status);
        Assert.Equal(1, unknown.Body.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task The_default_page_is_50()
    {
        await using var env = await NewAsync();
        await SeedAccountAsync(env, env.Alice);
        await env.Ledger.ExecuteAsync("""
            INSERT INTO orders (id, account_id, symbol, side, type, status, quantity, created_at, updated_at, version)
            SELECT gen_random_uuid(), @a, 'BTCUSDT', 'buy', 'market', 'filled', 100000000, @t - n * interval '1 second', @t, 2 FROM generate_series(1, 60) n
            """, ("a", env.Alice), ("t", T0));

        var first = await ListAsync(env, env.Alice);
        Assert.Equal(50, first.Body.GetProperty("items").GetArrayLength());
        Assert.Equal(JsonValueKind.String, first.Body.GetProperty("nextCursor").ValueKind);
        Assert.Equal(new[] { 50, 10 }, (await WalkAsync(env, env.Alice, "")).Select(p => p.Count));
        Assert.Equal(new[] { 60 }, (await WalkAsync(env, env.Alice, "?limit=100")).Select(p => p.Count));
    }

    // ---------------------------------------------------------------- 10. no side effects

    [Fact]
    public async Task Reads_write_nothing_and_never_create_an_account()
    {
        await using var env = await NewAsync();
        await env.SetPriceAsync("100.00000000");
        var placed = await env.BuyAsync(env.Alice, "1.00000000");
        var id = placed.Body.GetProperty("id").GetString()!;
        var carol = Guid.NewGuid();
        var before = await TableCountsAsync(env);

        Assert.Equal(404, (await GetAsync(env, carol, Guid.NewGuid().ToString())).Status);
        Assert.Equal(404, (await GetAsync(env, carol, id)).Status);
        var list = await ListAsync(env, carol);
        Assert.Equal(200, list.Status);
        Assert.Equal(0, list.Body.GetProperty("items").GetArrayLength());
        Assert.Equal(200, (await GetAsync(env, env.Alice, id)).Status);
        Assert.Equal(200, (await ListAsync(env, env.Alice, "?status=filled")).Status);

        Assert.Equal(before, await TableCountsAsync(env));
        Assert.Equal(0L, await env.Ledger.ScalarAsync<long>("SELECT count(*) FROM accounts WHERE id = @a", ("a", carol)));
    }

    [Fact]
    public async Task No_order_id_or_cursor_reaches_the_logs_even_with_aspnetcore_at_information()
    {
        await using var env = await OrderEnv.CreateAsync(pg, valkey, aspNetCoreLogLevel: "Information");
        await SeedAccountAsync(env, env.Alice);
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++) ids.Add(await SeedOrderAsync(env, env.Alice, T0.AddSeconds(i)));
        var page = await ListAsync(env, env.Alice, "?limit=1");
        var cursor = page.Body.GetProperty("nextCursor").GetString()!;
        await ListAsync(env, env.Alice, "?limit=1&cursor=" + Uri.EscapeDataString(cursor));
        await ListAsync(env, env.Alice, "?cursor=broken*");
        foreach (var id in ids) await GetAsync(env, env.Alice, id.ToString());

        string all;
        lock (env.Ledger.Logs.Lines) all = string.Join("\n", env.Ledger.Logs.Lines);
        Assert.DoesNotContain(cursor, all);
        foreach (var id in ids) Assert.DoesNotContain(id.ToString("D"), all, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- 11. the index (D5)

    [Fact]
    public async Task The_list_query_reads_the_cursor_index_without_sorting()
    {
        await using var env = await NewAsync();
        await env.Ledger.ExecuteAsync("""
            INSERT INTO accounts (id, cash_micro) SELECT ('00000000-0000-0000-0000-' || lpad(a::text, 12, '0'))::uuid, 1 FROM generate_series(1, 50) a;
            INSERT INTO orders (id, account_id, symbol, side, type, status, quantity, limit_price, created_at, updated_at, version)
            SELECT gen_random_uuid(), ('00000000-0000-0000-0000-' || lpad((n % 50 + 1)::text, 12, '0'))::uuid, 'BTCUSDT', 'buy', 'limit',
                   (ARRAY['filled','cancelled','rejected'])[n % 3 + 1], 100000000, 100000000, @t - n * interval '1 second', @t, 2
            FROM generate_series(1, 20000) n;
            ANALYZE orders; ANALYZE fills;
            """, ("t", T0));
        var account = Guid.Parse("00000000-0000-0000-0000-000000000007");

        foreach (var (status, cursor) in new[] { (false, false), (true, false), (false, true), (true, true) })
        {
            await using var c = new NpgsqlConnection(env.Ledger.ConnectionString);
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand("EXPLAIN " + Ledger.Api.Features.Orders.ListOrders.ListOrdersEndpoint.Sql(status, cursor), c);
            foreach (var p in Ledger.Api.Features.Orders.ListOrders.ListOrdersEndpoint.Parameters(account, status ? "filled" : null, cursor ? (T0.AddHours(-1), Guid.Empty) : null, 51))
                cmd.Parameters.Add(p);
            var plan = new StringBuilder();
            await using (var r = await cmd.ExecuteReaderAsync())
                while (await r.ReadAsync()) plan.AppendLine(r.GetString(0));

            // always the account's slice of the cursor index, never a scan of the whole table; without a cursor, or without a status filter, the
            // rows come out of the index already ordered (no sort). With a status filter AND a cursor the planner may take a bitmap scan of the
            // account's rows and sort the few that match: bounded by one account's orders, and its own choice (E6.7 Result, deviation).
            var text = plan.ToString();
            Assert.True(text.Contains("ix_orders_account_cursor") && !text.Contains("Seq Scan on orders"), $"status={status} cursor={cursor}\n{text}");
            if (!(status && cursor)) Assert.False(text.Contains("Sort"), $"status={status} cursor={cursor}\n{text}");
        }
    }
}
