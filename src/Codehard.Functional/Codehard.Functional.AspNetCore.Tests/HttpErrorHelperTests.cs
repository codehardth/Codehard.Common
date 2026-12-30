using System.Net;
using LanguageExt;
using LanguageExt.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using static Codehard.Functional.AspNetCore.GuardExtensions;
using static LanguageExt.Prelude;

namespace Codehard.Functional.AspNetCore.Tests;

public class HttpErrorHelperTests
{
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task FailedGuardPreservesExplicitStatusThroughBothRunners(HttpStatusCode status)
    {
        var check = status switch
        {
            HttpStatusCode.BadRequest => GuardWithBadRequest(false, "Guard failed"),
            HttpStatusCode.NotFound => GuardWithNotFound(false, "Guard failed"),
            _ => GuardWithHttpStatus(false, status, "Guard failed"),
        };
        var effect =
            from value in liftEff(() => 42)
            from _ in check
            select value;

        await AssertResponse(effect.RunToResult(), status, "Guard failed");
        await AssertResponse(await effect.RunToResultAsync(), status, "Guard failed");
    }

    [Fact]
    public void PassingGuardPreservesSuccess()
    {
        var effect =
            from value in liftEff(() => 42)
            from _ in GuardWithBadRequest(true)
            select value;

        Assert.Equal(42, Assert.IsType<ObjectResult>(effect.RunToResult()).Value);
    }

    [Fact]
    public async Task FlattenWithHttpStatusPreservesStatusAndJoinsMessages()
    {
        var errors = Seq(Error.New("First"), Error.New("Second"));
        HttpResultError error = errors.Flatten(HttpStatusCode.BadRequest, '|');
        var effect = Eff<int>.LiftIO(IO.fail<int>(error));

        await AssertResponse(effect.RunToResult(), HttpStatusCode.BadRequest, "First|Second");
        await AssertResponse(await effect.RunToResultAsync(), HttpStatusCode.BadRequest, "First|Second");
    }

    [Fact]
    public async Task FlattenWithNumericCodeRemainsADomainFailure()
    {
        var errors = Seq(Error.New("First"), Error.New("Second"));
        var error = errors.Flatten(400);

        Assert.Equal(400, error.Code);
        Assert.IsNotType<HttpResultError>(error);
        Assert.IsNotType<HttpResultError>(errors.Flatten(default));
        await AssertResponse(Fin.Fail<int>(error).MatchToResult(), HttpStatusCode.InternalServerError, "First\nSecond");
    }

    private static async Task AssertResponse(IActionResult result, HttpStatusCode status, string message)
    {
        var http = new DefaultHttpContext { TraceIdentifier = "guard-trace" };
        using var body = new MemoryStream();
        http.Response.Body = body;
        await result.ExecuteResultAsync(new ActionContext { HttpContext = http });

        Assert.Equal((int)status, http.Response.StatusCode);
        Assert.Equal(message, Assert.IsType<ErrorWrapperActionResult>(result).Error.Message);
        Assert.Equal(http.TraceIdentifier, http.Response.Headers["x-trace-id"]);
    }
}
