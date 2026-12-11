namespace Scynett.Hubtel.Payments.Infrastructure.Storage;

/// <summary>
/// Keys used in <see cref="IPendingTransactionsStore"/>.
/// </summary>
/// <remarks>
/// A pending transaction is normally keyed by the Hubtel transaction id. That id only exists once Hubtel
/// has answered, so a payment whose answer was lost (timeout, dropped connection, 5xx) would otherwise
/// never be recorded and never be reconciled. Before sending the request the SDK therefore stores a
/// <i>provisional</i> entry keyed by the client reference; it is replaced by the real id when Hubtel
/// answers, removed when Hubtel definitively rejects the request, and left in place — for the pending
/// transactions worker to resolve — when the outcome is unknown.
/// </remarks>
public static class PendingTransactionKeys
{
    /// <summary>Prefix marking a provisional entry keyed by client reference.</summary>
    public const string ClientReferencePrefix = "ref:";

    /// <summary>Builds the provisional key for a client reference.</summary>
    public static string ForClientReference(string clientReference)
        => ClientReferencePrefix + clientReference;

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="key"/> is a provisional key, yielding the
    /// client reference it was built from.
    /// </summary>
    public static bool TryGetClientReference(string? key, out string clientReference)
    {
        if (key is not null
            && key.Length > ClientReferencePrefix.Length
            && key.StartsWith(ClientReferencePrefix, StringComparison.Ordinal))
        {
            clientReference = key[ClientReferencePrefix.Length..];
            return true;
        }

        clientReference = string.Empty;
        return false;
    }
}
