using Ledger.Api.Infrastructure;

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
    catch (Exception e) when (e is Npgsql.NpgsqlException or InvalidOperationException or TimeoutException or ArgumentException)
    {
        Console.Error.WriteLine($"error: migrating the ledger database failed: {e.GetType().Name}");
        return 1;
    }
}

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.MapGet("/healthz", () => Results.Ok());

app.Run();
return 0;
