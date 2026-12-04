namespace Ledger.Tests.Outbox;

/// <summary>E6.6 check 8: a bad relay setting stops the service at start and names the variable only.</summary>
public class RelayStartTests
{
    [Theory]
    [InlineData("LEDGER_RELAY_BATCH", "0")]
    [InlineData("LEDGER_RELAY_BATCH", "abc")]
    [InlineData("LEDGER_RELAY_POLL_MS", "-1")]
    public async Task A_bad_relay_setting_stops_the_service_at_start_and_names_the_variable_only(string name, string value)
    {
        var dll = Path.Combine(AppContext.BaseDirectory, "Ledger.Api.dll");
        var info = new System.Diagnostics.ProcessStartInfo("dotnet", $"\"{dll}\"") { RedirectStandardError = true, RedirectStandardOutput = true };
        info.Environment["LEDGER_DB_CONNECTION"] = "Host=127.0.0.1;Port=1;Database=x;Username=secretuser;Password=secretpass";
        info.Environment["LEDGER_KAFKA_BOOTSTRAP_SERVERS"] = "secret-broker.invalid:9092";
        info.Environment[name] = value;
        info.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        using var process = System.Diagnostics.Process.Start(info)!;
        var errors = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(2, process.ExitCode);
        Assert.Contains(name, errors);
        Assert.DoesNotContain("secretpass", errors);
        Assert.DoesNotContain("secret-broker", errors);
    }
}
