using System.Net;
using LanguageExt;
using LanguageExt.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using static LanguageExt.Prelude;

namespace Codehard.Functional.AspNetCore.Tests;

public class ControllerResultMappingTests
{
    // Keep T generic to exercise the same overload resolution as application wrappers.
    private static async Task<IActionResult> Run<T>(Eff<T> effect, bool useAsync) =>
        useAsync
            ? await effect.RunToResultAsync(HttpStatusCode.Created)
            : effect.RunToResult(HttpStatusCode.Created);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoneReturnsNotFoundRegardlessOfSuccessStatus(bool useAsync)
    {
        var result = await Run(liftEff(() => Option<int>.None), useAsync);

        Assert.IsType<NotFoundResult>(result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SomeReturnsUnwrappedValueWithSuccessStatus(bool useAsync)
    {
        var result = await Run(liftEff(() => Some(0)), useAsync);

        var response = Assert.IsType<ObjectResult>(result);
        Assert.Equal(201, response.StatusCode);
        Assert.Equal(0, Assert.IsType<int>(response.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SomePreservesActionResultsAndUnitSemantics(bool useAsync)
    {
        IActionResult action = new NoContentResult();

        Assert.Same(action, await Run(liftEff(() => Some(action)), useAsync));
        var result = await Run(liftEff(() => Some(unit)), useAsync);
        Assert.Equal(201, Assert.IsType<StatusCodeResult>(result).StatusCode);
    }

    [Fact]
    public void OnlyTheDeclaredOuterOptionIsUnwrapped()
    {
        var inner = Option<int>.None;
        var nested = liftEff(() => Some(inner)).RunToResult();
        var boxed = liftEff(() => (object)inner).RunToResult();

        Assert.Equal(inner, Assert.IsType<ObjectResult>(nested).Value);
        Assert.Equal(inner, Assert.IsType<ObjectResult>(boxed).Value);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(404)]
    [InlineData(409)]
    [InlineData(10001)]
    public async Task DomainCodeDoesNotSetHttpStatus(int code)
    {
        var error = Error.New(code, "Domain failure");
        var effect = Eff<Option<int>>.LiftIO(IO.fail<Option<int>>(error));

        foreach (var result in new[]
                 {
                     Fin.Fail<int>(error).MatchToResult(),
                     Fin.Fail<Option<int>>(error).MatchToResult(),
                     effect.RunToResult(),
                     await effect.RunToResultAsync(),
                 })
        {
            var wrapper = Assert.IsType<ErrorWrapperActionResult>(result);
            Assert.Equal(error, wrapper.Error.Inner.IfNone(Errors.None));
            var http = new DefaultHttpContext { TraceIdentifier = "test-trace" };
            using var body = new MemoryStream();
            http.Response.Body = body;
            await result.ExecuteResultAsync(new ActionContext { HttpContext = http });

            Assert.Equal(500, http.Response.StatusCode);
            Assert.Equal(http.TraceIdentifier, http.Response.Headers["x-trace-id"]);
            Assert.False(http.Response.Headers.ContainsKey("x-error-code"));
        }
    }

    [Fact]
    public async Task MapperCanTranslateDomainErrorsAcrossAllEntryPoints()
    {
        var error = Error.New(200, "Duplicate order");
        var effect = Eff<Option<int>>.LiftIO(IO.fail<Option<int>>(error));
        var mapper = new Mock<IHttpErrorMapper>(MockBehavior.Strict);
        var conflict = new ConflictResult();
        mapper.Setup(m => m.Map(error)).Returns(conflict);

        Assert.Same(conflict, Fin.Fail<Option<int>>(error).MatchToResult(mapper.Object));
        Assert.Same(conflict, effect.RunToResult(mapper.Object));
        Assert.Same(conflict, await effect.RunToResultAsync(mapper.Object));
        mapper.Verify(m => m.Map(error), Times.Exactly(3));
    }

    [Fact]
    public void UnmappedErrorFallsBackToInternalServerError()
    {
        var error = Error.New(404, "Unrecognized failure");
        var mapper = new Mock<IHttpErrorMapper>();
        mapper.Setup(m => m.Map(error)).Returns((IActionResult?)null);

        var result = Fin.Fail<int>(error).MatchToResult(mapper.Object);

        var wrapper = Assert.IsType<ErrorWrapperActionResult>(result);
        Assert.Equal(HttpStatusCode.InternalServerError, wrapper.Error.StatusCode);
        Assert.Equal(error, wrapper.Error.Inner.IfNone(Errors.None));
        mapper.Verify(m => m.Map(error), Times.Once);
    }

    [Fact]
    public async Task ExplicitHttpErrorsAndSuccessfulOptionsBypassMapper()
    {
        var mapper = new Mock<IHttpErrorMapper>(MockBehavior.Strict);
        var error = HttpResultError.New(HttpStatusCode.Conflict, "Duplicate order", "order.duplicate");
        var effect = Eff<Option<int>>.LiftIO(IO.fail<Option<int>>(error));

        var sync = effect.RunToResult(mapper.Object);
        var asyncResult = await effect.RunToResultAsync(mapper.Object);

        Assert.Same(error, Assert.IsType<ErrorWrapperActionResult>(sync).Error);
        Assert.Same(error, Assert.IsType<ErrorWrapperActionResult>(asyncResult).Error);
        Assert.IsType<NotFoundResult>(liftEff(() => Option<int>.None).RunToResult(mapper.Object));
        var some = await liftEff(() => Some(42)).RunToResultAsync(mapper.Object, HttpStatusCode.Created);
        Assert.Equal(42, Assert.IsType<ObjectResult>(some).Value);
        mapper.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task PositionalDefaultStillBindsToSuccessStatus()
    {
        var effect = liftEff(() => 42);

        Assert.Equal(0, Assert.IsType<ObjectResult>(Fin.Succ(42).MatchToResult(default)).StatusCode);
        Assert.Equal(0, Assert.IsType<ObjectResult>(effect.RunToResult(default)).StatusCode);
        Assert.Equal(0, Assert.IsType<ObjectResult>(await effect.RunToResultAsync(default)).StatusCode);
    }
}
