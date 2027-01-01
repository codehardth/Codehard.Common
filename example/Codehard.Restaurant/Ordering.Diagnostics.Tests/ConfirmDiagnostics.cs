using LanguageExt;

namespace Codehard.Restaurant.Ordering.Diagnostics.Tests;

// RX.1 probes the A1 command boundary. This is an explicit logical path, not a
// captured runtime stack. Only known A1 rejection codes identify a domain guard.
internal sealed record ConfirmTrace(string Step, string? Origin, bool Succeeded, int? ErrorCode)
{
    public string LogicalStack => Origin is null ? Step : $"{Step} > {Origin}";
}

internal sealed class ConfirmDiagnostics(bool enabled, Action<ConfirmTrace>? listener)
{
    private const string Step = nameof(ConfirmOrder) + "." + nameof(ConfirmOrder.Handle);
    private const string Guard = nameof(Order) + "." + nameof(Order.Confirm);

    // The probe receives a completed Fin. It cannot re-run the effect or stage changes.
    public Fin<Order> Observe(Fin<Order> result)
    {
        if (!enabled || listener is null) return result;

        var trace = result.Match(
            Succ: _ => new ConfirmTrace(Step, null, true, null),
            Fail: error => new ConfirmTrace(Step, error.Code is 1001 or 1002 ? Guard : null,
                false, error.Code));

        try
        {
            listener(trace);
        }
        catch (Exception)
        {
            // A broken observer must neither replace the outcome nor trigger a retry.
        }

        return result;
    }
}
