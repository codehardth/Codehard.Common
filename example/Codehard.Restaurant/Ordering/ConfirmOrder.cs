using LanguageExt;

namespace Codehard.Restaurant.Ordering;

// The caller supplies a synchronous staging boundary for this in-memory example.
// A rejection never stages state or messages. No database or broker is involved.
internal static class ConfirmOrder
{
    public static Fin<Order> Handle(
        Order order, DateTimeOffset now, Action<DomainChange<Order>> stage) =>
        order.Confirm(now).Match(
            Succ: change =>
            {
                stage(change);
                return Fin.Succ(change.State);
            },
            Fail: error => Fin.Fail<Order>(error));
}
