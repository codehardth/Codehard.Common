using LanguageExt;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace Codehard.Restaurant.Ordering.Persistence.Tests;

// B2 boundary only. Routing, authentication and real HTTP requests belong to R3.
internal static class DraftCommands
{
    public static Results<Ok<long>, BadRequest, Conflict> ReplaceLines(
        DraftEdit edit, long expectedVersion, Seq<OrderLine> lines, DateTimeOffset now)
    {
        try
        {
            return edit.Original.ReviseLines(lines, now).Match<Results<Ok<long>, BadRequest, Conflict>>(
                Succ: change => lines.DistinctBy(x => x.MenuItemId).Count() != lines.Count
                    ? TypedResults.BadRequest()
                    : TypedResults.Ok(edit.Save(change.State, expectedVersion)),
                Fail: _ => TypedResults.BadRequest());
        }
        catch (DbUpdateConcurrencyException)
        {
            return TypedResults.Conflict();
        }
    }
}
