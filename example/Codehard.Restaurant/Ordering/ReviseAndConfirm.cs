using LanguageExt;

namespace Codehard.Restaurant.Ordering;

internal static class ReviseAndConfirm
{
    public static Fin<DomainChange<Order>> Run(
        Order order, Seq<OrderLine> lines, DateTimeOffset revisedAt, DateTimeOffset confirmedAt) =>
        order.ReviseLines(lines, revisedAt)
             .Bind(change => change.Then(revised => revised.Confirm(confirmedAt)));

    // Stage only the complete batch. A failed second command discards the revision.
    public static Fin<Order> Handle(
        Order order, Seq<OrderLine> lines, DateTimeOffset revisedAt, DateTimeOffset confirmedAt,
        Action<DomainChange<Order>> stage) =>
        Run(order, lines, revisedAt, confirmedAt).Match(
            Succ: change =>
            {
                stage(change);
                return Fin.Succ(change.State);
            },
            Fail: error => Fin.Fail<Order>(error));
}
