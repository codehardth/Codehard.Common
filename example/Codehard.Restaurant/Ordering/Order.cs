using Codehard.Common.DomainModel;
using LanguageExt;
using LanguageExt.Common;
using static LanguageExt.Prelude;

namespace Codehard.Restaurant.Ordering;

// Each command contributes only its own events. Compose by command order, never timestamp.
internal sealed record DomainChange<T>(T State, Seq<IDomainEvent> Events)
{
    public Fin<DomainChange<T>> Then(Func<T, Fin<DomainChange<T>>> next) =>
        next(State).Map(change => new DomainChange<T>(change.State, Events + change.Events));
}

internal sealed record OrderLinesRevised(Guid Id, DateTimeOffset Timestamp) : IDomainEvent<Guid>;
internal sealed record OrderConfirmed(Guid Id, DateTimeOffset Timestamp) : IDomainEvent<Guid>;
internal sealed record OrderLine(Guid MenuItemId, int Quantity, decimal UnitPrice);
internal enum OrderStatus { Draft, Confirmed }

internal sealed record Order : IAggregateRoot
{
    public Guid Id { get; }
    public Seq<OrderLine> Lines { get; }
    public Option<string> Note { get; }
    public OrderStatus Status { get; private init; } = OrderStatus.Draft;
    public Option<DateTimeOffset> ConfirmedAt { get; private init; } = None;

    private Order(Guid id, Seq<OrderLine> lines, Option<string> note) =>
        (Id, Lines, Note) = (id, lines, note);

    public static Validation<Seq<string>, Order> CreateDraft(
        Guid id, Seq<OrderLine> lines, Option<string> note)
    {
        var errors = Seq<string>();
        if (id == Guid.Empty) errors = errors.Add("order.id.required");

        var index = 0;
        foreach (var line in lines)
        {
            var path = $"lines[{index++}]";
            if (line is null)
            {
                errors = errors.Add($"{path}.required");
                continue;
            }
            if (line.MenuItemId == Guid.Empty) errors = errors.Add($"{path}.menuItemId.required");
            if (line.Quantity <= 0) errors = errors.Add($"{path}.quantity.invalid");
            if (line.UnitPrice < 0) errors = errors.Add($"{path}.unitPrice.invalid");
        }

        // An empty draft is valid until a caller asks to confirm it.
        return errors.IsEmpty
            ? Validation.Success<Seq<string>, Order>(new Order(id, lines, note))
            : Validation.Fail<Seq<string>, Order>(errors);
    }

    // An explicit empty replacement clears a draft. The caller supplies price snapshots.
    public Fin<DomainChange<Order>> ReviseLines(Seq<OrderLine> lines, DateTimeOffset now)
    {
        if (Status != OrderStatus.Draft)
            return Fin.Fail<DomainChange<Order>>(Error.New(1002, "order.already_confirmed"));

        return CreateDraft(Id, lines, Note).Match(
            Fail: errors => Fin.Fail<DomainChange<Order>>(Error.New(1003, string.Join(", ", errors))),
            Succ: revised => Fin.Succ(new DomainChange<Order>(
                revised, Seq<IDomainEvent>(new OrderLinesRevised(Id, now)))));
    }

    public Fin<DomainChange<Order>> Confirm(DateTimeOffset now)
    {
        if (Status != OrderStatus.Draft)
            return Fin.Fail<DomainChange<Order>>(Error.New(1002, "order.already_confirmed"));
        if (Lines.IsEmpty)
            return Fin.Fail<DomainChange<Order>>(Error.New(1001, "order.empty"));

        var next = this with { Status = OrderStatus.Confirmed, ConfirmedAt = Some(now) };
        return Fin.Succ(new DomainChange<Order>(next, Seq<IDomainEvent>(new OrderConfirmed(Id, now))));
    }
}
