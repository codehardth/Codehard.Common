using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Codehard.Restaurant.Ordering.Persistence.Tests;

public sealed partial class DraftEditTests
{
    private static AddItemRequest Request() => new(Guid.NewGuid(), D.MenuItemId, 1, 40m);

    private ItemAdded Add(AddItemRequest request) =>
        Assert.IsType<Ok<ItemAdded>>(DraftCommands.AddItem(options, DraftId, request, Now).Result).Value!;

    private static void AssertAddConflict(IResult result, string expectedCode)
    {
        var conflict = Assert.IsType<Conflict<AddItemError>>(result);
        Assert.Equal(409, conflict.StatusCode);
        Assert.Equal(expectedCode, conflict.Value!.Code);
    }

    private int ReceiptCount()
    {
        using var db = new DraftDb(options);
        return db.Set<AddItemReceipt>().Count(x => x.DraftId == DraftId);
    }

    [Fact]
    public async Task Three_diners_add_to_the_same_version_without_losing_items()
    {
        var rice = Request() with { Instructions = "ไม่ใส่ผัก" };
        var moreRice = Request() with { Instructions = "ไม่ใส่ไข่", Quantity = 2 };
        var tea = Request() with { MenuItemId = Item(5).MenuItemId, UnitPrice = 25m };
        var results = await Race(rice, moreRice, tea);
        var added = results.Select(r => Assert.IsType<Ok<ItemAdded>>(r).Value!).ToArray();

        Assert.Equal(new long[] { 2, 3, 4 }, added.Select(x => x.Version).Order());
        Assert.Equal(3, added.Select(x => x.OrderLineId).Distinct().Count());
        Assert.Equal(3, ReceiptCount());
        using var reload = new DraftEdit(options, DraftId);
        Assert.Equal(4, reload.OriginalVersion);
        Assert.Equal(6, reload.Original.Lines.Count);
        Assert.Equal(new[] { A, B, C }, reload.Original.Lines.Take(3).ToArray());
        foreach (var (request, result) in new[] { rice, moreRice, tea }.Zip(added))
        {
            var line = reload.Original.Lines.Single(x => x.OrderLineId == result.OrderLineId);
            Assert.Equal(new OrderLine(result.OrderLineId, request.MenuItemId, request.Quantity,
                request.UnitPrice, request.Instructions), line);
            Assert.Equal(result, Add(request));
        }
        Assert.Equal(0, saves);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Racing_retries_commit_once_and_reject_a_different_payload(bool mismatch)
    {
        var first = Request();
        var second = mismatch ? first with { Quantity = 2 } : first;
        var results = await Race(first, second);
        var success = results.OfType<Ok<ItemAdded>>().ToArray();
        Assert.Equal(mismatch ? 1 : 2, success.Length);
        if (mismatch)
            AssertAddConflict(Assert.Single(results, r => r is not Ok<ItemAdded>), "RequestIdPayloadMismatch");
        var original = Assert.Single(success.Select(x => x.Value!).Distinct());
        var winner = results[0] is Ok<ItemAdded> ? first : second;
        Assert.Equal(original, Add(winner));
        Assert.Equal(2, original.Version);
        Assert.Equal(1, ReceiptCount());
        using var reload = new DraftEdit(options, DraftId);
        Assert.Equal(2, reload.OriginalVersion);
        Assert.Equal(4, reload.Original.Lines.Count);
        var item = reload.Original.Lines.Single(x => x.MenuItemId == D.MenuItemId);
        Assert.Equal(original.OrderLineId, item.OrderLineId);
        Assert.Equal(winner.Quantity, item.Quantity);
    }

    [Fact]
    public void Two_identical_additions_remain_independently_editable_by_line_id()
    {
        var first = Add(Request());
        var second = Add(Request());
        Assert.NotEqual(first.OrderLineId, second.OrderLineId);
        using var edit = new DraftEdit(options, DraftId);
        var changed = edit.Original.Lines.Map(x => x.OrderLineId == first.OrderLineId
            ? x with { Quantity = 5, Instructions = "no egg" } : x);
        var result = DraftCommands.ReplaceLines(edit, 3, changed, Now);
        Assert.Equal(4, Assert.IsType<Ok<long>>(result.Result).Value);
        using var reload = new DraftEdit(options, DraftId);
        var lines = reload.Original.Lines.ToDictionary(x => x.OrderLineId);
        Assert.Equal(5, lines[first.OrderLineId].Quantity);
        Assert.Equal("no egg", lines[first.OrderLineId].Instructions);
        Assert.Equal(1, lines[second.OrderLineId].Quantity);
        Assert.Null(lines[second.OrderLineId].Instructions);
    }

    [Fact]
    public void Replay_after_removal_returns_the_original_receipt_without_resurrecting_the_line()
    {
        var request = Request() with { UnitPrice = 10.12340m, Instructions = "ไม่เผ็ด" };
        var original = Add(request);
        Assert.Equal(1, saves);
        AssertVersionSql(1);
        using var edit = new DraftEdit(options, DraftId);
        Assert.Equal(3, edit.Save(Revise(edit.Original, [A, B, C]), 2));
        writes.Clear();

        Assert.Equal(original, Add(request with { UnitPrice = 10.1234m }));
        foreach (var other in new[] { request with { MenuItemId = A.MenuItemId },
            request with { Quantity = 3 }, request with { UnitPrice = 99m }, request with { Instructions = null } })
            AssertAddConflict(DraftCommands.AddItem(options, DraftId, other, Now.AddDays(1)).Result,
                "RequestIdPayloadMismatch");

        Assert.Empty(writes);
        Assert.Equal(2, saves);
        Assert.Equal(1, ReceiptCount());
        using var reload = new DraftEdit(options, DraftId);
        Assert.Equal(3, reload.OriginalVersion);
        Assert.Equal(new[] { A, B, C }, reload.Original.Lines.ToArray());
    }

    [Fact]
    public void A_request_id_is_scoped_to_one_draft()
    {
        var otherId = Guid.NewGuid();
        using var db = new DraftDb(options);
        db.Add(new DraftRow { Id = otherId });
        db.SaveChanges();
        var request = Request();
        var first = Add(request);
        var second = DraftCommands.AddItem(options, otherId, request, Now);
        var added = Assert.IsType<Ok<ItemAdded>>(second.Result).Value!;
        Assert.NotEqual(first.OrderLineId, added.OrderLineId);
        Assert.Equal(2, added.Version);
        using var other = new DraftEdit(options, otherId);
        Assert.Equal(added.OrderLineId, Assert.Single(other.Original.Lines).OrderLineId);
    }

    [Fact]
    public void Invalid_input_does_not_reserve_a_request_id()
    {
        var request = Request();
        foreach (var invalid in new[] { request with { RequestId = Guid.Empty }, request with { Quantity = 0 },
            request with { UnitPrice = 10.12345m }, request with { MenuItemId = Guid.Empty } })
            Assert.IsType<BadRequest>(DraftCommands.AddItem(options, DraftId, invalid, Now).Result);
        Assert.Empty(writes);
        Assert.Equal(0, saves);
        Assert.Equal(0, ReceiptCount());
        Assert.Equal(2, Add(request).Version);
    }

    [Fact]
    public void Retry_limit_rolls_back_every_line_and_receipt_and_leaves_the_request_reusable()
    {
        var request = Request();
        int attempts = 0;
        var busy = WithBeforeSave(() =>
        {
            AdvanceDraftVersion();
            Assert.True(++attempts <= DraftCommands.MaxAttempts);
        });

        AssertAddConflict(DraftCommands.AddItem(busy, DraftId, request, Now).Result,
            "ConcurrencyRetryExhausted");
        Assert.Equal(DraftCommands.MaxAttempts, attempts);
        Assert.Equal(0, ReceiptCount());
        using var reload = new DraftEdit(options, DraftId);
        Assert.Equal(1 + attempts, reload.OriginalVersion);
        Assert.Equal(new[] { A, B, C }, reload.Original.Lines.ToArray());
        Assert.Equal(2 + attempts, Add(request).Version);
    }

    [Fact]
    public void Last_attempt_loser_returns_committed_receipt()
    {
        var request = Request();
        var (result, winner) = LoseLastAttempt(request, request);
        Assert.Equal(winner, Assert.IsType<Ok<ItemAdded>>(result).Value);
    }

    [Fact]
    public void Last_attempt_loser_rejects_mismatched_payload()
    {
        var request = Request();
        var (result, _) = LoseLastAttempt(request, request with { Quantity = 2 });
        AssertAddConflict(result, "RequestIdPayloadMismatch");
    }

    [Fact]
    public void Stale_ReplaceLines_cannot_remove_concurrent_AddItem()
    {
        using var stale = new DraftEdit(options, DraftId);
        var added = Add(Request());
        var result = DraftCommands.ReplaceLines(stale, stale.OriginalVersion, [A with { Quantity = 5 }, B, C], Now);
        Assert.Equal(409, Assert.IsType<Conflict>(result.Result).StatusCode);

        using var reload = new DraftEdit(options, DraftId);
        Assert.Equal(2, reload.OriginalVersion);
        Assert.Equal(new[] { A, B, C, D with { OrderLineId = added.OrderLineId } }, reload.Original.Lines.ToArray());
        Assert.Equal(1, ReceiptCount());
    }

    private void AdvanceDraftVersion()
    {
        using var other = new DraftDb(options);
        Assert.Equal(1, other.Set<DraftRow>().Where(x => x.Id == DraftId)
            .ExecuteUpdate(set => set.SetProperty(x => x.Version, x => x.Version + 1)));
    }

    private (IResult Result, ItemAdded Winner) LoseLastAttempt(AddItemRequest request, AddItemRequest competing)
    {
        int attempts = 0;
        ItemAdded? winner = null;
        var busy = WithBeforeSave(() =>
        {
            // The last writer commits after the receipt lookup but before this save starts.
            Assert.True(++attempts <= DraftCommands.MaxAttempts);
            if (attempts == DraftCommands.MaxAttempts)
                winner = Add(competing);
            else
                AdvanceDraftVersion();
        });

        var result = DraftCommands.AddItem(busy, DraftId, request, Now).Result;
        Assert.Equal(DraftCommands.MaxAttempts, attempts);
        Assert.NotNull(winner);
        Assert.Equal(1, ReceiptCount());
        using var reload = new DraftEdit(options, DraftId);
        Assert.Equal(1 + attempts, reload.OriginalVersion);
        Assert.Equal(reload.OriginalVersion, winner.Version);
        Assert.Equal(winner, reload.FindReceipt(request.RequestId)!.Result);
        Assert.Equal(4, reload.Original.Lines.Count);
        var line = reload.Original.Lines.Single(x => x.OrderLineId == winner.OrderLineId);
        Assert.Equal(competing.Quantity, line.Quantity);
        return (result, winner);
    }

    private async Task<IResult[]> Race(params AddItemRequest[] requests)
    {
        // All readers must see the same root and no receipt. Do not block subsequent retry attempts.
        using var ready = new CountdownEvent(requests.Length);
        int arrivals = 0;
        var racing = WithBeforeSave(() =>
        {
            if (Interlocked.Increment(ref arrivals) > requests.Length) return;
            ready.Signal();
            Assert.True(ready.Wait(TimeSpan.FromSeconds(30)), "Timed out waiting for all writers.");
        });
        return await Task.WhenAll(requests.Select(r => Task.Factory.StartNew(
            () => DraftCommands.AddItem(racing, DraftId, r, Now).Result,
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
    }

    private DbContextOptions<DraftDb> WithBeforeSave(Action action) =>
        new DbContextOptionsBuilder<DraftDb>(concurrentOptions).AddInterceptors(new BeforeSave(action)).Options;

    private sealed class BeforeSave(Action action) : SaveChangesInterceptor
    {
        public override InterceptionResult<int> SavingChanges(
            DbContextEventData eventData, InterceptionResult<int> result)
        {
            action();
            return result;
        }
    }
}
