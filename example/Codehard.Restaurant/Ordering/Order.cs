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
internal sealed record OrderLine(
    Guid OrderLineId, Guid MenuItemId, int Quantity, decimal UnitPrice, string? Instructions = null);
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
        Guid id, Seq<OrderLine> lines, Option<string> note) =>
        (ValidateId(id), ValidateLines(lines))
            .Apply((validId, validLines) => new Order(validId, validLines, note))
            .As();

    private static Validation<Seq<string>, Guid> ValidateId(Guid id) =>
        id != Guid.Empty
            ? Validation.Success<Seq<string>, Guid>(id)
            : Validation.Fail<Seq<string>, Guid>(Seq("order.id.required"));

    // Traverse collects errors in input order. An empty draft is valid until confirmation.
    private static Validation<Seq<string>, Seq<OrderLine>> ValidateLines(Seq<OrderLine> lines)
    {
        var fields = lines.Map((line, index) => (line, index))
            .Traverse<Validation<Seq<string>>, OrderLine>(x => ValidateLine(x.line, x.index))
            .As();
        var ids = lines.Where(x => x is not null).Select(x => x.OrderLineId);
        return (fields, Ensure(ids.Distinct().Count() == ids.Count(), "lines.orderLineId.duplicate"))
            .Apply((items, _) => items).As();
    }

    private static Validation<Seq<string>, OrderLine> ValidateLine(OrderLine? line, int index)
    {
        var path = $"lines[{index}]";
        if (line is null)
            return Validation.Fail<Seq<string>, OrderLine>(Seq($"{path}.required"));

        return (
            Ensure(line.OrderLineId != Guid.Empty, $"{path}.orderLineId.required"),
            Ensure(line.MenuItemId != Guid.Empty, $"{path}.menuItemId.required"),
            Ensure(line.Quantity > 0, $"{path}.quantity.invalid"),
            Ensure(IsValidUnitPrice(line.UnitPrice), $"{path}.unitPrice.invalid")
        ).Apply((_, _, _, _) => line).As();
    }

    // Price snapshots must round-trip exactly. Trailing zeroes do not change the value.
    private static bool IsValidUnitPrice(decimal price) =>
        price is >= 0m and <= 99_999_999_999_999.9999m && decimal.Round(price, 4) == price;

    private static Validation<Seq<string>, Unit> Ensure(bool condition, string error) =>
        condition
            ? Validation.Success<Seq<string>, Unit>(unit)
            : Validation.Fail<Seq<string>, Unit>(Seq(error));

    // Reapply this intent to a fresh draft after a conflict. Never reuse a stale list.
    public Fin<DomainChange<Order>> AddItem(OrderLine item, DateTimeOffset now) =>
        ReviseLines(Lines.Add(item), now);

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
