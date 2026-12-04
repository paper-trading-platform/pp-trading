using System.Text.RegularExpressions;

namespace Ledger.Api.Infrastructure.Outbox;

/// <summary>How a relay round behaves. `Batch` rows at most per round; `Poll` is the wait when there was nothing to send; a failure waits `BackoffStart`, doubling up to `BackoffMax`; a standby looks again every `StandbyRetry`.</summary>
public sealed record RelayOptions(int Batch, TimeSpan Poll, TimeSpan BackoffStart, TimeSpan BackoffMax, TimeSpan StandbyRetry);

/// <summary>
/// The relay's settings from the environment (E6.6): `LEDGER_KAFKA_BOOTSTRAP_SERVERS` (unset: the relay is off), `LEDGER_RELAY_ENABLED` (true or false),
/// `LEDGER_RELAY_POLL_MS` (10 to 60000, default 200) and `LEDGER_RELAY_BATCH` (1 to 1000, default 100). A bad value stops the service at start; the error
/// names the variable and never its value.
/// </summary>
public sealed partial record RelaySettings(bool Enabled, string BootstrapServers, RelayOptions Options)
{
    [GeneratedRegex(@"^[0-9]{1,5}\z")]
    private static partial Regex Digits();

    public static RelaySettings? TryRead(IConfiguration config, out string? badVariable)
    {
        badVariable = null;
        var poll = 200;
        var batch = 100;
        if (!ReadInt(config, "LEDGER_RELAY_POLL_MS", 10, 60_000, ref poll) || !ReadInt(config, "LEDGER_RELAY_BATCH", 1, 1000, ref batch))
        {
            var pollOk = true;
            var probe = 200;
            pollOk = ReadInt(config, "LEDGER_RELAY_POLL_MS", 10, 60_000, ref probe);
            badVariable = pollOk ? "LEDGER_RELAY_BATCH" : "LEDGER_RELAY_POLL_MS";
            return null;
        }
        var servers = config["LEDGER_KAFKA_BOOTSTRAP_SERVERS"]?.Trim();
        var enabled = !string.IsNullOrWhiteSpace(servers);
        var flag = config["LEDGER_RELAY_ENABLED"];
        if (!string.IsNullOrWhiteSpace(flag))
        {
            if (flag != "true" && flag != "false")
            {
                badVariable = "LEDGER_RELAY_ENABLED";
                return null;
            }
            enabled &= flag == "true";
        }
        return new RelaySettings(enabled, servers ?? "",
            new RelayOptions(batch, TimeSpan.FromMilliseconds(poll), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5)));
    }

    private static bool ReadInt(IConfiguration config, string name, int min, int max, ref int value)
    {
        var text = config[name];
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (!Digits().IsMatch(text) || int.Parse(text, System.Globalization.CultureInfo.InvariantCulture) is var n && (n < min || n > max)) return false;
        value = n;
        return true;
    }
}
