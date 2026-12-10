using System.Text.Json;
using Json.Schema;
using Ledger.Tests.Orders;
using Ledger.Tests.Persistence;

namespace Ledger.Tests.Accounts;

/// <summary>
/// E6.2: the first authenticated call creates the account with 100,000 USD, once, and only for a valid token. In the orders collection since E8.1:
/// an account with positions reads their prices from Valkey, so those tests need a real one.
/// </summary>
[Collection(OrdersCollection.Name)]
public class AccountTests(PostgresFixture pg, ValkeyFixture valkey)
{
    /// <summary>A ledger with a reachable Valkey that holds no price for BTCUSDT (deleted here, whatever ran before), so BTCUSDT positions count at cost (E8.1).</summary>
    private async Task<LedgerEnv> WithValkeyAsync()
    {
        await using (var redis = await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync(valkey.Connection))
            await redis.GetDatabase().KeyDeleteAsync("price:latest:BTCUSDT");
        return await LedgerEnv.CreateAsync(pg, configure: (_, b) => b.UseSetting("LEDGER_REDIS_CONNECTION", valkey.Connection));
    }

    private const long StartingCash = 100_000_000_000; // 100,000.000000 USD in micro-USD

    private static void AssertValid(JsonSchema schema, JsonElement body)
    {
        var result = schema.Evaluate(body, new EvaluationOptions { OutputFormat = OutputFormat.List });
        Assert.True(result.IsValid, body.GetRawText());
    }

    [Fact]
    public async Task The_first_call_creates_the_account_with_exactly_100000_USD_and_one_initial_deposit()
    {
        await using var env = await LedgerEnv.CreateAsync(pg);
        var r = await env.GetAccountAsync(env.TokenFor(env.Alice));
        Assert.Equal(200, r.Status);
        Assert.Equal(env.Alice.ToString(), r.Body.GetProperty("accountId").GetString()); // the account id is the user id
        Assert.Equal("USD", r.Body.GetProperty("currency").GetString());
        Assert.Equal("100000.000000", r.Body.GetProperty("cash").GetString());
        Assert.Equal("0.000000", r.Body.GetProperty("reservedCash").GetString());
        Assert.Equal("0.000000", r.Body.GetProperty("positionsValue").GetString());
        Assert.Equal("100000.000000", r.Body.GetProperty("equity").GetString());
        Assert.Equal("2026-01-02T12:00:00Z", r.Body.GetProperty("asOf").GetString());

        Assert.Equal(1, await env.AccountCountAsync());
        Assert.Equal(StartingCash, await env.ScalarAsync<long>("SELECT cash_micro FROM accounts WHERE id = @id", ("id", env.Alice)));
        Assert.Equal(1, await env.ScalarAsync<long>("SELECT count(*) FROM ledger_entries WHERE account_id = @id", ("id", env.Alice)));
        Assert.Equal(StartingCash, await env.ScalarAsync<long>("SELECT amount_micro FROM ledger_entries WHERE account_id = @id AND kind = 'initial_deposit'", ("id", env.Alice)));
    }

    [Fact]
    public async Task A_second_call_changes_nothing()
    {
        await using var env = await LedgerEnv.CreateAsync(pg);
        var token = env.TokenFor(env.Alice);
        await env.GetAccountAsync(token);
        var again = await env.GetAccountAsync(token);
        Assert.Equal(200, again.Status);
        Assert.Equal("100000.000000", again.Body.GetProperty("cash").GetString());
        Assert.Equal(1, await env.AccountCountAsync());
        Assert.Equal(1, await env.ScalarAsync<long>("SELECT count(*) FROM ledger_entries"));
    }

    [Fact]
    public async Task Thirty_parallel_first_calls_leave_exactly_one_account_and_one_deposit()
    {
        await using var env = await LedgerEnv.CreateAsync(pg);
        var token = env.TokenFor(env.Alice);
        var replies = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => env.GetAccountAsync(token)));
        Assert.All(replies, r =>
        {
            Assert.Equal(200, r.Status);
            Assert.Equal("100000.000000", r.Body.GetProperty("cash").GetString());
        });
        Assert.Equal(1, await env.AccountCountAsync());
        Assert.Equal(1, await env.ScalarAsync<long>("SELECT count(*) FROM ledger_entries"));
        // the books balance: the entries add up to the cash
        Assert.Equal(await env.ScalarAsync<long>("SELECT cash_micro FROM accounts"), await env.ScalarAsync<long>("SELECT sum(amount_micro)::bigint FROM ledger_entries"));
    }

    [Fact]
    public async Task Two_users_get_two_accounts_that_do_not_touch()
    {
        await using var env = await LedgerEnv.CreateAsync(pg);
        var a = await env.GetAccountAsync(env.TokenFor(env.Alice));
        var b = await env.GetAccountAsync(env.TokenFor(env.Bob));
        Assert.Equal(env.Alice.ToString(), a.Body.GetProperty("accountId").GetString());
        Assert.Equal(env.Bob.ToString(), b.Body.GetProperty("accountId").GetString());
        Assert.Equal(2, await env.AccountCountAsync());
        Assert.Equal(2, await env.ScalarAsync<long>("SELECT count(*) FROM ledger_entries"));
        Assert.Equal(1, await env.ScalarAsync<long>("SELECT count(*) FROM ledger_entries WHERE account_id = @id", ("id", env.Bob)));
    }

    [Fact]
    public async Task The_account_id_comes_only_from_the_token_not_from_the_request()
    {
        await using var env = await LedgerEnv.CreateAsync(pg);
        var r = await env.SendAsync(HttpMethod.Get, $"/account?accountId={env.Bob}&userId={env.Bob}", env.TokenFor(env.Alice));
        Assert.Equal(env.Alice.ToString(), r.Body.GetProperty("accountId").GetString());
        Assert.Equal(1, await env.AccountCountAsync());
        Assert.Equal(0, await env.ScalarAsync<long>("SELECT count(*) FROM accounts WHERE id = @id", ("id", env.Bob)));
    }

    [Fact]
    public async Task The_answer_fits_the_contract_and_money_is_strings()
    {
        var account = ContractFiles.Schema("contracts/openapi/ledger.yaml", "Account");
        var problem = ContractFiles.Schema("contracts/openapi/common.yaml", "Problem");
        await using var env = await LedgerEnv.CreateAsync(pg);
        var ok = await env.GetAccountAsync(env.TokenFor(env.Alice));
        AssertValid(account, ok.Body);
        foreach (var field in new[] { "cash", "reservedCash", "positionsValue", "equity" }) Assert.Equal(JsonValueKind.String, ok.Body.GetProperty(field).ValueKind);
        var refused = await env.GetAccountAsync(null);
        Assert.Equal(401, refused.Status);
        AssertValid(problem, refused.Body);
        Assert.Equal("application/problem+json", refused.ContentHeaders.ContentType?.MediaType);
    }

    [Fact]
    public async Task Every_wrong_token_is_one_plain_401_and_creates_no_account()
    {
        await using var env = await LedgerEnv.CreateAsync(pg);
        var now = env.Time.GetUtcNow();
        var other = new TestKey("k1"); // the same kid as the published key, another key
        var good = env.TokenFor(env.Alice);
        var wrong = new Dictionary<string, (string? Token, string? Header)>
        {
            ["no header"] = (null, null),
            ["Bearer with nothing"] = (null, "Bearer "),
            ["another scheme"] = (null, "Basic " + Convert.ToBase64String("a:b"u8.ToArray())),
            ["token without a scheme"] = (null, good),
            ["malformed"] = ("not.a.jwt", null),
            ["HS256 with the public key as the secret"] = (Tokens.MintHs256(env.Key, env.Alice, now), null),
            ["alg none"] = (Tokens.MintNone(env.Key, env.Alice, now), null),
            ["forged signature with the published kid"] = (Tokens.Mint(other, env.Alice, now), null),
            ["payload changed after signing"] = (Tokens.Tamper(good, env.Bob), null),
            ["wrong issuer"] = (Tokens.Mint(env.Key, env.Alice, now, issuer: "someone-else"), null),
            ["wrong audience"] = (Tokens.Mint(env.Key, env.Alice, now, audience: "another-service"), null),
            ["expired beyond the skew"] = (Tokens.Mint(env.Key, env.Alice, now, expiresIn: TimeSpan.FromSeconds(-31)), null),
            ["not yet valid"] = (Tokens.Mint(env.Key, env.Alice, now, notBeforeIn: TimeSpan.FromSeconds(31)), null),
            ["no exp"] = (Tokens.Mint(env.Key, env.Alice, now, exp: false), null),
            ["no sub"] = (Tokens.Mint(env.Key, null, now), null),
            ["sub not a GUID"] = (Tokens.Mint(env.Key, null, now, rawSub: "alice"), null),
            ["sub the empty GUID"] = (Tokens.Mint(env.Key, Guid.Empty, now), null),
            ["unknown kid"] = (Tokens.Mint(new TestKey("nobody-published-this"), env.Alice, now), null),
            ["the right signature but another kid"] = (Tokens.MintWithKid(env.Key, "k-other", env.Alice, now), null),
            ["the right signature but no kid"] = (Tokens.MintWithKid(env.Key, null, env.Alice, now), null),
            ["over 8 KB"] = (good + new string('a', 9000), null),
        };
        var bodies = new HashSet<string>();
        foreach (var (name, (token, header)) in wrong)
        {
            var r = await env.SendAsync(HttpMethod.Get, "/account", token, header);
            Assert.True(r.Status == 401, $"{name}: answered {r.Status}");
            Assert.Equal("Bearer", string.Join(",", r.Headers.WwwAuthenticate.Select(a => a.Scheme)));
            bodies.Add(r.Body.GetProperty("type").GetString() + "|" + r.Body.GetProperty("title").GetString());
        }
        Assert.Single(bodies); // the same answer whatever was wrong
        Assert.Equal(0, await env.AccountCountAsync()); // and nobody got an account out of it
        Assert.Equal(0, await env.ScalarAsync<long>("SELECT count(*) FROM ledger_entries"));
    }

    [Fact]
    public async Task Two_Authorization_headers_are_refused_and_create_nothing()
    {
        await using var env = await LedgerEnv.CreateAsync(pg);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/account");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + env.TokenFor(env.Alice));
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + env.TokenFor(env.Bob));
        using var response = await env.Client.SendAsync(request);
        Assert.Equal(401, (int)response.StatusCode);
        Assert.Equal(0, await env.AccountCountAsync());
    }

    [Fact]
    public async Task With_the_key_set_unreachable_every_token_is_a_401_and_no_account_is_made()
    {
        await using var env = await LedgerEnv.CreateAsync(pg);
        env.Jwks.Down = true;
        Assert.Equal(401, (await env.GetAccountAsync(env.TokenFor(env.Alice))).Status);
        Assert.Equal(0, await env.AccountCountAsync());
        env.Jwks.Down = false;
        env.Time.Advance(TimeSpan.FromSeconds(31)); // the throttle between fetches
        Assert.Equal(200, (await env.GetAccountAsync(env.TokenFor(env.Alice))).Status); // it recovers when auth is back
    }

    [Fact]
    public async Task No_token_payload_or_user_id_reaches_a_log()
    {
        await using var env = await LedgerEnv.CreateAsync(pg);
        var good = env.TokenFor(env.Alice);
        var bad = Tokens.Mint(new TestKey("zz"), env.Bob, env.Time.GetUtcNow());
        await env.GetAccountAsync(good);
        await env.GetAccountAsync(bad);
        env.Jwks.Down = true;
        env.Time.Advance(TimeSpan.FromSeconds(700));
        await env.GetAccountAsync(good);
        string all;
        lock (env.Logs.Lines) all = string.Join("\n", env.Logs.Lines);
        Assert.DoesNotContain(good, all);
        Assert.DoesNotContain(bad, all);
        Assert.DoesNotContain(good.Split('.')[1], all);
        Assert.DoesNotContain(env.Alice.ToString(), all);
        Assert.DoesNotContain("auth.test", all);
    }

    [Fact]
    public async Task Cash_is_what_is_free_to_spend_and_equity_counts_reserved_cash_once()
    {
        // contract: cash is free to spend, reservedCash is held for open limit buys, equity = cash + reservedCash + positionsValue.
        // The stored cash_micro is the total (reserved_micro <= cash_micro), so the free cash is the difference.
        await using var env = await WithValkeyAsync(); // a BTCUSDT position with no price: valued at its cost basis
        await env.GetAccountAsync(env.TokenFor(env.Alice)); // creates the account
        await env.ExecuteAsync("UPDATE accounts SET reserved_micro = 10000000000 WHERE id = @id", ("id", env.Alice)); // 10,000.000000 reserved
        await env.ExecuteAsync("INSERT INTO positions (account_id, symbol, quantity, committed_quantity, cost_basis_micro, realized_pnl_micro) VALUES (@id, 'BTCUSDT', 12345678, 0, 8083692221, 0)", ("id", env.Alice));
        var r = await env.GetAccountAsync(env.TokenFor(env.Alice));
        Assert.Equal("90000.000000", r.Body.GetProperty("cash").GetString()); // 100,000 total minus 10,000 held
        Assert.Equal("10000.000000", r.Body.GetProperty("reservedCash").GetString());
        Assert.Equal("8083.692221", r.Body.GetProperty("positionsValue").GetString());
        Assert.Equal("108083.692221", r.Body.GetProperty("equity").GetString()); // 90,000 + 10,000 + 8,083.692221: the reserved cash once
    }

    [Fact]
    public async Task One_users_positions_never_show_in_another_users_account()
    {
        await using var env = await WithValkeyAsync(); // a BTCUSDT position with no price: valued at its cost basis
        await env.GetAccountAsync(env.TokenFor(env.Alice));
        await env.GetAccountAsync(env.TokenFor(env.Bob));
        await env.ExecuteAsync("INSERT INTO positions (account_id, symbol, quantity, committed_quantity, cost_basis_micro, realized_pnl_micro) VALUES (@id, 'BTCUSDT', 100000000, 0, 5000000000, 0)", ("id", env.Alice));
        Assert.Equal("5000.000000", (await env.GetAccountAsync(env.TokenFor(env.Alice))).Body.GetProperty("positionsValue").GetString());
        Assert.Equal("0.000000", (await env.GetAccountAsync(env.TokenFor(env.Bob))).Body.GetProperty("positionsValue").GetString());
    }

    [Fact]
    public async Task A_database_that_cannot_be_reached_is_the_contracts_problem_with_no_detail()
    {
        var problem = ContractFiles.Schema("contracts/openapi/common.yaml", "Problem");
        await using var env = await LedgerEnv.CreateAsync(pg, brokenDatabase: true);
        var r = await env.GetAccountAsync(env.TokenFor(env.Alice));
        Assert.Equal(500, r.Status);
        Assert.Equal("application/problem+json", r.ContentHeaders.ContentType?.MediaType);
        AssertValid(problem, r.Body);
        Assert.Equal("urn:pptrade:problem:internal", r.Body.GetProperty("type").GetString());
        Assert.DoesNotContain("127.0.0.1", r.Raw);
        Assert.DoesNotContain("Npgsql", r.Raw);
        string all;
        lock (env.Logs.Lines) all = string.Join("\n", env.Logs.Lines);
        Assert.DoesNotContain("Password=none", all); // the connection string never reaches a log
    }

    [Fact]
    public async Task The_service_refuses_to_start_without_a_database_and_names_the_variable_only()
    {
        var dll = Path.Combine(AppContext.BaseDirectory, "Ledger.Api.dll");
        Assert.True(File.Exists(dll));
        var info = new System.Diagnostics.ProcessStartInfo("dotnet", $"\"{dll}\"") { RedirectStandardError = true, RedirectStandardOutput = true };
        info.Environment["LEDGER_DB_CONNECTION"] = "";
        info.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        using var process = System.Diagnostics.Process.Start(info)!;
        var errors = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(2, process.ExitCode);
        Assert.Contains("LEDGER_DB_CONNECTION", errors);
    }
}
