using Codehard.Common.DomainModel;
using LanguageExt;
using LanguageExt.Common;
using Xunit;
using static LanguageExt.Prelude;

namespace Codehard.Restaurant.Ordering.Tests;

public sealed class ConfirmOrderTests
{
    private static readonly Guid Id = Guid.Parse("15953377-33bb-45ab-855e-77a8662b9ed9");
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 12, 0, 0, TimeSpan.FromHours(7));
    private static readonly OrderLine Rice = new(Guid.NewGuid(), Guid.Parse("34fab99a-6b46-4d26-9676-3d348dae8dc6"), 2, 80m);

    private static Order Draft(params OrderLine[] lines) =>
        Order.CreateDraft(Id, Seq<OrderLine>((IEnumerable<OrderLine>)lines), Some("ไม่ใส่ผัก")).Match(
            Succ: order => order, Fail: errors => throw new InvalidOperationException(errors.ToString()));

    private static T Success<T>(Fin<T> result) =>
        result.Match(value => value, error => throw new InvalidOperationException(error.Message));

    private static Error Rejection<T>(Fin<T> result) =>
        result.Match(_ => throw new InvalidOperationException("Expected rejection."), error => error);

    [Fact]
    public void AddItem_keeps_separate_lines_and_preserves_the_original_draft()
    {
        var draft = Draft(Rice);
        var extra = Rice with { OrderLineId = Guid.NewGuid(), Instructions = "ไม่ใส่ไข่" };
        var added = Success(draft.AddItem(extra, Now));

        Assert.Equal(new[] { Rice, extra }, added.State.Lines.ToArray());
        Assert.Equal(draft.Note, added.State.Note);
        Assert.Equal(Rice, Assert.Single(draft.Lines));
        Assert.Equal(new OrderLinesRevised(Id, Now), Assert.Single(added.Events));
        var confirmed = Success(added.State.Confirm(Now)).State;
        Assert.Equal(1002, Rejection(confirmed.AddItem(extra, Now)).Code);
    }

    [Fact]
    public void AddItem_requires_a_nonempty_unused_line_id()
    {
        var draft = Draft(Rice);
        Assert.Equal("lines[1].orderLineId.required",
            Rejection(draft.AddItem(Rice with { OrderLineId = Guid.Empty }, Now)).Message);
        Assert.Equal("lines.orderLineId.duplicate",
            Rejection(draft.AddItem(Rice with { MenuItemId = Guid.NewGuid() }, Now)).Message);
        Assert.Equal(Rice, Assert.Single(draft.Lines));
    }

    [Fact]
    public void Confirm_returns_a_new_state_and_one_event_without_changing_the_draft()
    {
        var draft = Draft(Rice);
        var change = Success(draft.Confirm(Now));

        Assert.NotSame(draft, change.State);
        Assert.Equal(OrderStatus.Draft, draft.Status);
        Assert.True(draft.ConfirmedAt.IsNone);
        Assert.Equal(Rice, Assert.Single(draft.Lines));
        Assert.Equal(Id, change.State.Id);
        Assert.Equal(OrderStatus.Confirmed, change.State.Status);
        Assert.Equal(Some(Now), change.State.ConfirmedAt);
        Assert.Equal(Some("ไม่ใส่ผัก"), change.State.Note);
        Assert.Equal(Rice, Assert.Single(change.State.Lines));
        Assert.Equal(new OrderConfirmed(Id, Now), Assert.IsType<OrderConfirmed>(Assert.Single(change.Events)));
    }

    [Fact]
    public void Separate_evaluations_of_the_same_draft_keep_independent_event_batches()
    {
        var draft = Draft(Rice);
        var later = Now.AddMinutes(1);
        var first = Success(draft.Confirm(Now));
        var second = Success(draft.Confirm(later));

        Assert.Equal(new OrderConfirmed(Id, Now), Assert.Single(first.Events));
        Assert.Equal(new OrderConfirmed(Id, later), Assert.Single(second.Events));
        Assert.Equal(Some(Now), first.State.ConfirmedAt);
        Assert.Equal(Some(later), second.State.ConfirmedAt);
        Assert.Equal(OrderStatus.Draft, draft.Status);
    }

    [Fact]
    public void Successful_command_stages_one_save_and_one_message()
    {
        var spy = new StagingSpy();
        var confirmed = Success(ConfirmOrder.Handle(Draft(Rice), Now, spy.Stage));

        Assert.Same(confirmed, Assert.Single(spy.Saves));
        Assert.Equal(new OrderConfirmed(Id, Now), Assert.Single(spy.Messages));
    }

    [Fact]
    public void Empty_draft_fails_without_saving_or_staging_messages()
    {
        var spy = new StagingSpy();
        var empty = Draft();
        var error = Rejection(ConfirmOrder.Handle(empty, Now, spy.Stage));

        Assert.Equal(1001, error.Code);
        Assert.Equal("order.empty", error.Message);
        Assert.Empty(spy.Saves);
        Assert.Empty(spy.Messages);
        Assert.Equal(OrderStatus.Draft, empty.Status);
    }

    [Fact]
    public void Reconfirming_fails_without_saving_or_staging_another_message()
    {
        var spy = new StagingSpy();
        var first = Success(Draft(Rice).Confirm(Now));
        var error = Rejection(ConfirmOrder.Handle(first.State, Now.AddHours(1), spy.Stage));

        Assert.Equal(1002, error.Code);
        Assert.Equal("order.already_confirmed", error.Message);
        Assert.Empty(spy.Saves);
        Assert.Empty(spy.Messages);
        Assert.Equal(Some(Now), first.State.ConfirmedAt);
        Assert.Equal(new OrderConfirmed(Id, Now), Assert.Single(first.Events));
    }

    private static string[] DraftErrors(Guid id, Seq<OrderLine> lines) =>
        Order.CreateDraft(id, lines, None).Match(
            Succ: _ => throw new InvalidOperationException("Expected invalid input."),
            Fail: errors => errors.ToArray());

    [Fact]
    public void Input_validation_reports_every_invalid_field_before_creating_an_order()
    {
        var errors = DraftErrors(Guid.Empty,
            Seq(new OrderLine(Guid.NewGuid(), Guid.Empty, 0, -1m), Rice with { Quantity = -2 }));

        Assert.Equal(new[] { "order.id.required", "lines[0].menuItemId.required",
            "lines[0].quantity.invalid", "lines[0].unitPrice.invalid", "lines[1].quantity.invalid" },
            errors);
    }

    [Fact]
    public void CreateDraft_accumulates_all_field_errors_on_a_single_line()
    {
        var errors = DraftErrors(Id, Seq(new OrderLine(Guid.NewGuid(), Guid.Empty, 0, -1m)));

        Assert.Equal(new[]
        {
            "lines[0].menuItemId.required",
            "lines[0].quantity.invalid",
            "lines[0].unitPrice.invalid"
        }, errors);
    }

    [Fact]
    public void CreateDraft_preserves_error_order_and_indexes_across_valid_and_null_lines()
    {
        var errors = DraftErrors(Id, Seq(
            Rice with { OrderLineId = Guid.NewGuid(), Quantity = 0, UnitPrice = -1m },
            Rice,
            null!,
            Rice with { OrderLineId = Guid.NewGuid(), MenuItemId = Guid.Empty, Quantity = -2 }));

        Assert.Equal(new[]
        {
            "lines[0].quantity.invalid",
            "lines[0].unitPrice.invalid",
            "lines[2].required",
            "lines[3].menuItemId.required",
            "lines[3].quantity.invalid"
        }, errors);
    }

    [Fact]
    public void Draft_and_revision_reject_lossy_prices_with_indexed_errors()
    {
        var lines = Seq(
            Rice with { OrderLineId = Guid.NewGuid(), UnitPrice = 10.12345m },
            Rice,
            Rice with { OrderLineId = Guid.NewGuid(), UnitPrice = 100_000_000_000_000m });
        var errors = new[] { "lines[0].unitPrice.invalid", "lines[2].unitPrice.invalid" };
        Assert.Equal(errors, DraftErrors(Id, lines));

        var rejection = Rejection(Draft(Rice).ReviseLines(lines, Now));
        Assert.Equal(1003, rejection.Code);
        Assert.Equal(string.Join(", ", errors), rejection.Message);
    }

    [Fact]
    public void CreateDraft_preserves_valid_lines_in_input_order_including_zero_prices()
    {
        var free = Rice with { OrderLineId = Guid.NewGuid(), MenuItemId = Guid.NewGuid(), UnitPrice = 0m };

        var draft = Draft(Rice, free);

        Assert.Equal(new[] { Rice, free }, draft.Lines.ToArray());
    }

    private sealed class StagingSpy
    {
        public List<Order> Saves { get; } = [];
        public List<IDomainEvent> Messages { get; } = [];

        public void Stage(DomainChange<Order> change)
        {
            Saves.Add(change.State);
            Messages.AddRange(change.Events);
        }
    }
}
