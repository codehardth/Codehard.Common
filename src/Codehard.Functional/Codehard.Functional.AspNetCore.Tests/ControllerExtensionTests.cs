using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using static LanguageExt.Prelude;

namespace Codehard.Functional.AspNetCore.Tests;

public class ControllerExtensionTests
{
    [Theory]
    [InlineData(HttpStatusCode.OK, "FailSuccessfully")]
    [InlineData(HttpStatusCode.NotFound, "Err404")]
    [InlineData(HttpStatusCode.InternalServerError, "Err500")]
    public async Task FailedEffectWritesStatusErrorCodeAndTraceId(
        HttpStatusCode expectedStatusCode, string errorCode)
    {
        var eff = liftEff(async () => await ValueTask.FromException<int>(new Exception("Something went wrong")));
        var http = new DefaultHttpContext { TraceIdentifier = "test-trace" };
        using var body = new MemoryStream();
        http.Response.Body = body;

        var result = await eff.MapFailToHttpResultError(expectedStatusCode, errorCode).RunToResultAsync();
        await result.ExecuteResultAsync(new ActionContext { HttpContext = http });

        Assert.IsType<ErrorWrapperActionResult>(result);
        Assert.Equal((int)expectedStatusCode, http.Response.StatusCode);
        Assert.Equal(errorCode, http.Response.Headers["x-error-code"]);
        Assert.Equal(http.TraceIdentifier, http.Response.Headers["x-trace-id"]);
        Assert.Equal(http.TraceIdentifier, System.Text.Encoding.UTF8.GetString(body.ToArray()));
    }
}
