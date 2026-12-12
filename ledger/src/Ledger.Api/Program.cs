using Ledger.Api.Features.Accounts.GetAccount;
using Ledger.Api.Features.Orders.GetOrder;
using Ledger.Api.Features.Orders.ListOrders;
using Ledger.Api.Features.Orders.PlaceMarketOrder;
using Ledger.Api.Features.Portfolio.GetHistory;
using Ledger.Api.Features.Portfolio.GetPositions;
using Ledger.Api.Features.Portfolio.GetRealizedPnl;
using Ledger.Api.Infrastructure;
using Ledger.Api.Infrastructure.Auth;
using Ledger.Api.Infrastructure.Instruments;
using Ledger.Api.Infrastructure.Outbox;
using Ledger.Api.Infrastructure.Prices;
using Ledger.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

// `Ledger.Api migrate` applies the database migrations and exits (the E14a image runs it as a job).
if (args.Length > 0 && args[0] == "migrate")
{
    var connection = Environment.GetEnvironmentVariable("LEDGER_DB_CONNECTION");
    if (string.IsNullOrWhiteSpace(connection))
    {
        // The message names the variable only; a connection string holds a password and is never printed.
        Console.Error.WriteLine("error: LEDGER_DB_CONNECTION is not set (an Npgsql connection string)");
        return 2;
    }
    try
    {
        await LedgerDatabase.MigrateAsync(connection);
        Console.WriteLine("ledger database: migrations applied");
        return 0;
    }
    catch (Exception e)
    {
        Console.Error.WriteLine($"error: migrating the ledger database failed: {e.GetType().Name}");
        return 1;
    }
}

var builder = WebApplication.CreateBuilder(args);
// ASP.NET Core's request lines ("Request starting GET /orders/<id>?cursor=...") carry order ids and cursors: kept at Warning in code, so a
// deploy that raises Microsoft.AspNetCore to Information for debugging does not bring them back (E6.7 review).
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
// The connection string is read when the first request needs it (environment only; a password is never printed).
builder.Services.AddDbContext<LedgerDbContext>((sp, options) => options.UseNpgsql(sp.GetRequiredService<IConfiguration>()["LEDGER_DB_CONNECTION"]));
// The token check (E6.2): auth's keys come from AUTH_JWKS_URL (the compose network name by default), fetched on first use.
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.TryAddSingleton(_ => JwksHttp.Create());
builder.Services.AddSingleton(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    static TimeSpan Seconds(string? value, int fallback) => TimeSpan.FromSeconds(int.TryParse(value, out var n) && n > 0 ? n : fallback);
    return new JwksKeyStore(config["AUTH_JWKS_URL"] ?? "http://auth:8080/.well-known/jwks.json", sp.GetRequiredService<JwksHttp>(), sp.GetRequiredService<TimeProvider>(),
        Seconds(config["AUTH_JWKS_CACHE_SECONDS"], 300), Seconds(config["AUTH_JWKS_MIN_REFRESH_SECONDS"], 30), TimeSpan.FromSeconds(5), sp.GetRequiredService<ILogger<JwksKeyStore>>());
});
builder.Services.AddSingleton<TokenValidator>();
// The outbox relay (E6.6) runs in this process when LEDGER_KAFKA_BOOTSTRAP_SERVERS is set; one ledger instance at a time is active (an advisory lock).
builder.Services.AddHostedService<OutboxRelayService>();
// The order flow (E6.5): market-data-api for the instrument check, Valkey for the latest price; both read only, both fail closed.
builder.Services.TryAddSingleton(_ => MarketDataHttp.Create());
builder.Services.AddSingleton(sp => OrderSettings.TryRead(sp.GetRequiredService<IConfiguration>(), out _) ?? throw new InvalidOperationException("invalid order settings"));
builder.Services.AddSingleton(sp => new InstrumentCatalog(sp.GetRequiredService<MarketDataHttp>(), sp.GetRequiredService<OrderSettings>().MarketDataUrl, sp.GetRequiredService<OrderSettings>().InstrumentCache, sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton(sp => LatestPrices.FromConnectionString(sp.GetRequiredService<OrderSettings>().RedisConnection));
builder.Services.AddSingleton<RequireUser>();
var app = builder.Build();

if (OrderSettings.TryRead(app.Configuration, out var badVariable) is null)
{
    // The name only: a value is never printed.
    Console.Error.WriteLine($"error: {badVariable} is not valid");
    return 2;
}

if (RelaySettings.TryRead(app.Configuration, out var badRelayVariable) is null)
{
    Console.Error.WriteLine($"error: {badRelayVariable} is not valid");
    return 2;
}

if (string.IsNullOrWhiteSpace(app.Configuration["LEDGER_DB_CONNECTION"]))
{
    // The name only: a connection string holds a password and is never printed.
    Console.Error.WriteLine("error: LEDGER_DB_CONNECTION is not set (an Npgsql connection string)");
    return 2;
}

// An unexpected error (a database that cannot be reached, say) is the contract's plain problem: nothing about the cause, no exception text.
app.UseExceptionHandler(errors => errors.Run(async http =>
{
    http.Response.StatusCode = StatusCodes.Status500InternalServerError;
    await Results.Problem(type: "urn:pptrade:problem:internal", title: "Something went wrong", statusCode: StatusCodes.Status500InternalServerError).ExecuteAsync(http);
}));

app.MapGet("/healthz", () => Results.Ok());
app.MapGetAccount();
app.MapGetPositions();
app.MapGetRealizedPnl();
app.MapPlaceMarketOrder();
app.MapGetOrder();
app.MapListOrders();
app.MapGetHistory();

app.Run();
return 0;

// The integration tests start the real application through WebApplicationFactory<Program>.
public partial class Program;
