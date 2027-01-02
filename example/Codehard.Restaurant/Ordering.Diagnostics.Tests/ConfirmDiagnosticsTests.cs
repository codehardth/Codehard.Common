using System.Text.Json;
using LanguageExt;
using LanguageExt.Common;
using Xunit;
using static LanguageExt.Prelude;

namespace Codehard.Restaurant.Ordering.Diagnostics.Tests;

public sealed class ConfirmDiagnosticsTests
{
    private static readonly Guid Id = Guid.Parse("bbe1aa37-a2de-4a08-9d0f-67fa0363f46d");
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private static readonly OrderLine Rice = new(Guid.NewGuid(), Guid.Parse("677bfa37-1076-4a20-8c93-a9838ee4ae15"), 1, 80m);
    private const string PrivateNote = "NOTE-CANARY-5391";
    private const string PrivateToken = "TOKEN-CANARY-6682";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Observing_the_completed_Eff_preserves_the_result_and_stage_count(bool empty)
    {
        var draft = Order.CreateDraft(Id, empty ? Seq<OrderLine>() : Seq(Rice), Some(PrivateNote))
            .Match(Succ: order => order, Fail: errors => throw new InvalidOperationException(errors.ToString()));

        foreach (var mode in Enum.GetValues<Mode>())
        {
            var traces = new List<ConfirmTrace>();
            var staged = new List<DomainChange<Order>>();
            var executions = 0;

            void Listen(ConfirmTrace trace)
            {
                traces.Add(trace);
                if (mode == Mode.BrokenListener) throw new InvalidOperationException(PrivateToken);
            }

            var probe = new ConfirmDiagnostics(mode != Mode.Disabled, mode == Mode.NoListener ? null : Listen);
            Eff<Order> workflow = liftEff<Order>(() =>
            {
                executions++;
                return ConfirmOrder.Handle(draft, Now, staged.Add);
            });

            Assert.Equal(0, executions);
            Assert.Empty(staged);
            Assert.Empty(traces);
            var result = probe.Observe(workflow.Run());
            Assert.Equal(1, executions);
            Assert.Equal(OrderStatus.Draft, draft.Status);

            if (empty)
            {
                var error = result.Match(_ => throw new InvalidOperationException("Expected failure."), e => e);
                Assert.Equal(1001, error.Code);
                Assert.Equal("order.empty", error.Message);
                Assert.Empty(staged);
            }
            else
            {
                var state = result.Match(order => order, e => throw new InvalidOperationException(e.Message));
                var change = Assert.Single(staged);
                Assert.Same(change.State, state);
                Assert.Equal(OrderStatus.Confirmed, state.Status);
                Assert.Equal(Some(PrivateNote), state.Note);
                Assert.Equal(new OrderConfirmed(Id, Now), Assert.Single(change.Events));
            }

            if (mode is Mode.Disabled or Mode.NoListener)
            {
                Assert.Empty(traces);
                continue;
            }

            var trace = Assert.Single(traces);
            Assert.Equal("ConfirmOrder.Handle", trace.Step);
            Assert.Equal(!empty, trace.Succeeded);
            Assert.Equal(empty ? 1001 : (int?)null, trace.ErrorCode);
            Assert.Equal(empty ? "ConfirmOrder.Handle > Order.Confirm" : "ConfirmOrder.Handle", trace.LogicalStack);
            AssertSanitized(trace);
        }
    }

    [Fact]
    public void Unknown_Fin_failure_preserves_the_error_without_exporting_its_message_or_guessing_an_origin()
    {
        var traces = new List<ConfirmTrace>();
        var failure = Fin.Fail<Order>(Error.New(9999, PrivateToken));
        var result = new ConfirmDiagnostics(true, traces.Add).Observe(failure);
        Assert.Same(failure, result);
        var trace = Assert.Single(traces);
        Assert.False(trace.Succeeded);
        Assert.Equal(9999, trace.ErrorCode);
        Assert.Null(trace.Origin);
        Assert.Equal("ConfirmOrder.Handle", trace.LogicalStack);
        AssertSanitized(trace);
    }

    private static void AssertSanitized(ConfirmTrace trace)
    {
        var json = JsonSerializer.Serialize(trace);
        Assert.DoesNotContain(PrivateNote, json);
        Assert.DoesNotContain(PrivateToken, json);
        Assert.DoesNotContain(Id.ToString(), json);
        Assert.DoesNotContain(Rice.MenuItemId.ToString(), json);
    }

    private enum Mode { Disabled, NoListener, Listening, BrokenListener }
}
