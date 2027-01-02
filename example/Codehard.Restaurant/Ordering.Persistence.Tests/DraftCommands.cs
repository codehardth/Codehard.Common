using LanguageExt;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace Codehard.Restaurant.Ordering.Persistence.Tests;

using AddItemConflict = Microsoft.AspNetCore.Http.HttpResults.Conflict<AddItemError>;

internal sealed record AddItemRequest(
    Guid RequestId, Guid MenuItemId, int Quantity, decimal UnitPrice, string? Instructions = null);
internal sealed record ItemAdded(Guid OrderLineId, long Version);

internal sealed record AddItemError(string Code)
{
    public static readonly AddItemError RequestIdPayloadMismatch = new("RequestIdPayloadMismatch");
    public static readonly AddItemError ConcurrencyRetryExhausted = new("ConcurrencyRetryExhausted");
}

// B2 boundary only. Routing, authentication and real HTTP requests belong to R3.
internal static class DraftCommands
{
    internal const int MaxAttempts = 5;

    public static Results<Ok<ItemAdded>, BadRequest, AddItemConflict> AddItem(
        DbContextOptions<DraftDb> options, Guid draftId, AddItemRequest request, DateTimeOffset now)
    {
        if (request.RequestId == Guid.Empty)
            return TypedResults.BadRequest();

        // One line per intent. A retry rebases the same line on the latest draft.
        var item = new OrderLine(Guid.NewGuid(), request.MenuItemId, request.Quantity,
            request.UnitPrice, request.Instructions);
        for (var attempt = 0; ; attempt++)
        {
            using var edit = new DraftEdit(options, draftId);
            if (edit.FindReceipt(request.RequestId) is { } receipt)
                return receipt.Matches(request)
                    ? TypedResults.Ok(receipt.Result)
                    : TypedResults.Conflict(AddItemError.RequestIdPayloadMismatch);

            // Even after the last race, check for a committed receipt before returning 409.
            if (attempt == MaxAttempts)
                return TypedResults.Conflict(AddItemError.ConcurrencyRetryExhausted);

            try
            {
                return edit.AddItem(item, request.RequestId, now).Match<Results<Ok<ItemAdded>, BadRequest, AddItemConflict>>(
                    Succ: added => TypedResults.Ok(added),
                    Fail: _ => TypedResults.BadRequest());
            }
            catch (DbUpdateConcurrencyException)
            {
                // Dispose the failed context. Never retry a replacement or an unrelated database error.
            }
        }
    }

    public static Results<Ok<long>, BadRequest, Conflict> ReplaceLines(
        DraftEdit edit, long expectedVersion, Seq<OrderLine> lines, DateTimeOffset now)
    {
        try
        {
            return edit.Original.ReviseLines(lines, now).Match<Results<Ok<long>, BadRequest, Conflict>>(
                Succ: change => TypedResults.Ok(edit.Save(change.State, expectedVersion)),
                Fail: _ => TypedResults.BadRequest());
        }
        catch (DbUpdateConcurrencyException)
        {
            return TypedResults.Conflict();
        }
    }
}
