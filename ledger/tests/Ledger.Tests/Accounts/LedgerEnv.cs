using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Ledger.Api.Infrastructure;
using Ledger.Api.Infrastructure.Auth;
using Ledger.Tests.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Ledger.Tests.Accounts;

public sealed record Reply(int Status, JsonElement Body, string Raw, HttpResponseHeaders Headers, HttpContentHeaders ContentHeaders);

/// <summary>Captures every log line, to prove nothing secret reaches a log.</summary>
public sealed class LogSink : ILoggerProvider
{
    public List<string> Lines { get; } = [];
    public ILogger CreateLogger(string categoryName) => new Sink(this);
    public void Dispose() { }

    private sealed class Sink(LogSink owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (owner.Lines) owner.Lines.Add(formatter(state, exception) + (exception is null ? "" : " " + exception.GetType().Name + ": " + exception.Message));
        }
    }
}

/// <summary>The real ledger service on a migrated throwaway database, a fake auth that publishes keys, and a clock the test moves.</summary>
public sealed class LedgerEnv : IAsyncDisposable
{
    public static readonly DateTimeOffset Start = new(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);

    private WebApplicationFactory<Program> _factory = null!;

    public string ConnectionString { get; private set; } = "";
    public HttpClient Client { get; private set; } = null!;
    public FakeJwks Jwks { get; } = new();
    public FakeTimeProvider Time { get; } = new(Start);
    public LogSink Logs { get; } = new();
    public TestKey Key { get; } = new("k1");
    public Guid Alice { get; } = Guid.NewGuid();
    public Guid Bob { get; } = Guid.NewGuid();

    public static async Task<LedgerEnv> CreateAsync(PostgresFixture pg, bool publishKey = true, bool brokenDatabase = false, Action<LedgerEnv, Microsoft.AspNetCore.Hosting.IWebHostBuilder>? configure = null)
    {
        var env = new LedgerEnv();
        if (publishKey) env.Jwks.Keys.Add(env.Key.Jwk());
        env.ConnectionString = await pg.NewDatabaseAsync();
        await LedgerDatabase.MigrateAsync(env.ConnectionString);
        env._factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            // a database that cannot be reached: the service must answer with the contract's problem, not an empty 500
            b.UseSetting("LEDGER_DB_CONNECTION", brokenDatabase ? "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=2" : env.ConnectionString);
            b.UseSetting("AUTH_JWKS_URL", "http://auth.test/.well-known/jwks.json");
            configure?.Invoke(env, b);
            b.ConfigureTestServices(services =>
            {
                services.AddSingleton<TimeProvider>(env.Time);
                services.AddSingleton(new JwksHttp(new HttpClient(env.Jwks)));
                services.AddLogging(l => l.AddProvider(env.Logs));
            });
        });
        env.Client = env._factory.CreateClient();
        return env;
    }

    public string TokenFor(Guid user, TimeSpan? expiresIn = null) => Tokens.Mint(Key, user, Time.GetUtcNow(), expiresIn: expiresIn);

    public async Task<Reply> SendAsync(HttpMethod method, string path, string? token = null, string? authorization = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (authorization is not null) request.Headers.TryAddWithoutValidation("Authorization", authorization);
        else if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();
        var json = raw.Length == 0 ? default : JsonDocument.Parse(raw).RootElement.Clone();
        return new Reply((int)response.StatusCode, json, raw, response.Headers, response.Content.Headers);
    }

    public Task<Reply> GetAccountAsync(string? token) => SendAsync(HttpMethod.Get, "/account", token);

    /// <summary>One value from the database, read with its own connection (what is really stored, not what the service says).</summary>
    public async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    public async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    public async Task WaitForAsync(Func<Task<bool>> condition, int seconds = 60)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < end)
        {
            if (await condition()) return;
            await Task.Delay(50);
        }
        throw new TimeoutException("the condition was not met in time");
    }

    public Task<long> AccountCountAsync() => ScalarAsync<long>("SELECT count(*) FROM accounts");

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _factory.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
    }
}
