namespace Ledger.Api.Infrastructure;

/// <summary>
/// A service the order flow depends on (market-data-api, Valkey) did not answer or answered nonsense. The order is not placed (fail closed) and the
/// caller gets the contract's plain 500 problem. The message names the dependency only: never an address, a credential or a payload.
/// </summary>
public sealed class DependencyUnavailableException(string dependency) : Exception(dependency + " is not available");
