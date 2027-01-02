using Codehard.Common.DomainModel;
using LanguageExt;
using LanguageExt.Common;
using Xunit;
using static LanguageExt.Prelude;

namespace Codehard.Restaurant.Ordering.Tests;

public sealed class ReviseAndConfirmTests
{
    private static readonly Guid Id = Guid.Parse("abf07911-288c-4b1f-83d9-b2482da93660");
    private static readonly DateTimeOffset Now = new(2027, 1, 2, 12, 0, 0, TimeSpan.FromHours(7));
    private static readonly OrderLine Rice = new(Guid.NewGuid(), Guid.Parse("34fab99a-6b46-4d26-9676-3d348dae8dc6"), 1, 80m);
    private static readonly OrderLine Extra = Rice with { Quantity = 2 };

    private static Order Draft() =>
        Order.CreateDraft(Id, Seq(Rice), Some("ไม่ใส่ผัก")).Match(
            Fail: errors => throw new InvalidOperationException(errors.ToString()), Succ: order => order);

    private static T Success<T>(Fin<T> result) =>
        result.Match(Succ: value => value, Fail: error => throw new InvalidOperationException(error.Message));

    private static Error Rejection<T>(Fin<T> result) =>
        result.Match(Succ: _ => throw new InvalidOperationException("Expected rejection."), Fail: error => error);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Success_stages_the_final_order_once_with_events_in_command_order(int seconds)
    {
        var draft = Draft();
        var confirmedAt = Now.AddSeconds(seconds);
        var batches = new List<DomainChange<Order>>();

        var final = Success(ReviseAndConfirm.Handle(draft, Seq(Extra), Now, confirmedAt, batches.Add));

        var batch = Assert.Single(batches);
        Assert.Same(final, batch.State);
        Assert.Equal(Id, final.Id);
        Assert.Equal(OrderStatus.Confirmed, final.Status);
        Assert.Equal(Some(confirmedAt), final.ConfirmedAt);
        Assert.Equal(Some("ไม่ใส่ผัก"), final.Note);
        Assert.Equal(Extra, Assert.Single(final.Lines));
        Assert.Collection(batch.Events,
            item => Assert.Equal(new OrderLinesRevised(Id, Now), item),
            item => Assert.Equal(new OrderConfirmed(Id, confirmedAt), item));
        Assert.Equal(OrderStatus.Draft, draft.Status);
        Assert.True(draft.ConfirmedAt.IsNone);
        Assert.Equal(Rice, Assert.Single(draft.Lines));
    }

    [Fact]
    public void Empty_revision_can_stand_alone_but_failed_confirmation_stages_nothing()
    {
        var draft = Draft();
        var batches = new List<DomainChange<Order>>();
        var empty = Seq<OrderLine>();
        var revision = Success(draft.ReviseLines(empty, Now));
        Assert.Empty(revision.State.Lines);
        Assert.Equal(OrderStatus.Draft, revision.State.Status);
        Assert.Equal(new OrderLinesRevised(Id, Now), Assert.Single(revision.Events));

        var error = Rejection(ReviseAndConfirm.Handle(draft, empty, Now, Now, batches.Add));

        Assert.Equal(1001, error.Code);
        Assert.Empty(batches);
        Assert.Equal(Rice, Assert.Single(draft.Lines));
        Assert.Equal(OrderStatus.Draft, draft.Status);
    }

    [Fact]
    public void Invalid_revision_returns_all_input_errors_without_staging_anything()
    {
        var draft = Draft();
        var batches = new List<DomainChange<Order>>();
        var invalid = Seq(Rice with { Quantity = 0 }, Rice with { OrderLineId = Guid.NewGuid(), UnitPrice = -1m });

        var error = Rejection(ReviseAndConfirm.Handle(draft, invalid, Now, Now, batches.Add));

        Assert.Equal(1003, error.Code);
        Assert.Contains("lines[0].quantity.invalid", error.Message);
        Assert.Contains("lines[1].unitPrice.invalid", error.Message);
        Assert.Empty(batches);
        Assert.Equal(Rice, Assert.Single(draft.Lines));
    }

    [Fact]
    public void Already_confirmed_order_rejects_revision_without_replaying_events()
    {
        var previous = Success(Draft().Confirm(Now));
        var batches = new List<DomainChange<Order>>();

        var error = Rejection(ReviseAndConfirm.Handle(previous.State, Seq(Extra), Now, Now, batches.Add));

        Assert.Equal(1002, error.Code);
        Assert.Empty(batches);
        Assert.Equal(Rice, Assert.Single(previous.State.Lines));
        Assert.Equal(new OrderConfirmed(Id, Now), Assert.Single(previous.Events));
    }

    [Fact]
    public void Legacy_event_scan_only_sees_legacy_entities_and_never_replays_order_events()
    {
        var batch = Success(ReviseAndConfirm.Run(Draft(), Seq(Extra), Now, Now));
        var legacy = new LegacyOrder(Guid.Parse("295f3481-8bfb-4526-9824-63e6772273ca"));
        var oldEvent = new OrderConfirmed(legacy.Id, Now);
        legacy.Record(oldEvent);

        // Simulate an IEntity.Events scan while migrating only the new aggregate.
        object[] tracked = [legacy, batch.State];
        var legacyEvents = tracked.OfType<IEntity>().SelectMany(entity => entity.Events).ToArray();

        Assert.Same(oldEvent, Assert.Single(legacyEvents));
        Assert.False(typeof(IEntity).IsAssignableFrom(typeof(Order)));
        Assert.Collection(legacyEvents.Concat(batch.Events),
            e => Assert.Same(oldEvent, e),
            e => Assert.Equal(new OrderLinesRevised(Id, Now), e),
            e => Assert.Equal(new OrderConfirmed(Id, Now), e));
    }

    private sealed record LegacyOrder(Guid Key) : ImmutableEntity<Guid>(Key)
    {
        public void Record(OrderConfirmed item) => AddDomainEvent(item);
    }
}
