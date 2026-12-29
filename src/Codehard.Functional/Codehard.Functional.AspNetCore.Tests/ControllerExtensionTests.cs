using System.Net;
using LanguageExt;
using LanguageExt.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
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

    [Fact]
    public void WhenMatchToResultWithRegularError_ShouldLogWithWebApiExceptionHandler()
    {
        // Arrange
        var error = Error.New(500, "Test error message");
        var fin = Fin.Fail<string>(error);
        var mockLogger = new Mock<ILogger>();

        // Act
        var result = fin.MatchToResult(logger: mockLogger.Object);

        // Assert
        Assert.IsType<ErrorWrapperActionResult>(result);

        // Verify that Log was called with the error using WebApiExceptionHandler
        // The WebApiExceptionHandler will log with Information level since there's no exception
        mockLogger.Verify(
            x => x.Log(
                LogLevel.Information,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((o, t) =>
                    o.ToString()!.Contains("500") && o.ToString()!.Contains("Test error message")),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public void WhenMatchToResultWithHttpResultError_ShouldLogWithoutWebApiExceptionHandler()
    {
        // Arrange
        var httpError = HttpResultError.New(HttpStatusCode.BadRequest, "Bad request error");
        var fin = Fin.Fail<string>(httpError);
        var mockLogger = new Mock<ILogger>();

        // Act
        var result = fin.MatchToResult(logger: mockLogger.Object);

        // Assert
        Assert.IsType<ErrorWrapperActionResult>(result);

        // Verify that Log was called for HttpResultError (uses different logging path - LoggingExtensions.Log)
        mockLogger.Verify(
            x => x.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((o, t) =>
                    o.ToString()!.Contains("BadRequest") && o.ToString()!.Contains("Bad request error")),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public void WhenMatchToResultWithRegularErrorAndNullLogger_ShouldNotThrow()
    {
        // Arrange
        var error = Error.New(500, "Test error message");
        var fin = Fin.Fail<string>(error);

        // Act & Assert
        var exception = Record.Exception(() => fin.MatchToResult(logger: null));
        Assert.Null(exception);

        var result = fin.MatchToResult(logger: null);
        Assert.IsType<ErrorWrapperActionResult>(result);
    }

    [Fact]
    public void WhenMatchToResultWithErrorContainingException_ShouldLogAsError()
    {
        // Arrange
        var exception = new InvalidOperationException("Test exception");
        var error = Error.New(exception);
        var fin = Fin.Fail<string>(error);
        var mockLogger = new Mock<ILogger>();

        // Act
        var result = fin.MatchToResult(logger: mockLogger.Object);

        // Assert
        Assert.IsType<ErrorWrapperActionResult>(result);

        // Verify that LogError was called due to the exception (WebApiExceptionHandler behavior)
        mockLogger.Verify(
            x => x.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.Is<Exception>(ex => ex == exception),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void WhenMatchToResultWithCancellation_ShouldLogAsInformation(
        bool taskCanceled, bool preserveException)
    {
        Exception exception = taskCanceled
            ? new TaskCanceledException("Operation was canceled")
            : new OperationCanceledException("Operation was canceled");

        // LanguageExt v5 normalizes Error.New(exception) to Errors.Cancelled.
        // Supplying an explicit message keeps the original exception.
        var error = preserveException ? Error.New(exception.Message, exception) : Error.New(exception);
        var expectedMessage = preserveException ? exception.Message : Errors.Cancelled.Message;
        var expectedException = preserveException ? exception : null;
        var mockLogger = new Mock<ILogger>();

        var result = Fin.Fail<string>(error).MatchToResult(logger: mockLogger.Object);

        Assert.IsType<ErrorWrapperActionResult>(result);
        mockLogger.Verify(
            x => x.Log(
                LogLevel.Information,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((o, t) => o.ToString()!.Contains(expectedMessage)),
                It.Is<Exception?>(ex => ex == expectedException),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
        mockLogger.VerifyNoOtherCalls();
    }

    [Fact]
    public void WhenMatchToResultWithRegularErrorWithoutMessage_ShouldLogCodeOnly()
    {
        // Arrange
        var error = Error.New(404, ""); // Empty message
        var fin = Fin.Fail<string>(error);
        var mockLogger = new Mock<ILogger>();

        // Act
        var result = fin.MatchToResult(logger: mockLogger.Object);

        // Assert
        Assert.IsType<ErrorWrapperActionResult>(result);

        // Verify that Log was called with just the code when message is empty
        // This tests the WebApiExceptionHandler behavior for empty messages
        mockLogger.Verify(
            x => x.Log(
                LogLevel.Information,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((o, t) =>
                    o.ToString()!.Contains("404") && !o.ToString()!.Contains(":")),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public void WhenMatchToResultWithSuccessValue_ShouldNotLog()
    {
        // Arrange
        var fin = Fin.Succ("success value");
        var mockLogger = new Mock<ILogger>();

        // Act
        var result = fin.MatchToResult(logger: mockLogger.Object);

        // Assert
        Assert.IsType<ObjectResult>(result);
        var objectResult = (ObjectResult)result;
        Assert.Equal("success value", objectResult.Value);
        Assert.Equal(200, objectResult.StatusCode);

        // Verify that no logging occurred for successful results
        mockLogger.Verify(
            x => x.Log(
                It.IsAny<LogLevel>(),
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Never);
    }

    [Fact]
    public void WhenMatchToResultOptionWithRegularError_ShouldLogWithoutWebApiExceptionHandler()
    {
        // Arrange
        var error = Error.New(500, "Test error message");
        var fin = Fin.Fail<Option<string>>(error);
        var mockLogger = new Mock<ILogger>();

        // Act
        var result = fin.MatchToResult(logger: mockLogger.Object);

        // Assert
        Assert.IsType<ErrorWrapperActionResult>(result);

        // Verify that Log was called WITHOUT WebApiExceptionHandler (different from regular MatchToResult)
        // This method uses the default exception handler, not WebApiExceptionHandler.Instance
        mockLogger.Verify(
            x => x.Log(
                LogLevel.Information,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((o, t) =>
                    o.ToString()!.Contains("500") && o.ToString()!.Contains("Test error message")),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public void WhenMatchToResultOptionWithSomeValue_ShouldReturnObjectResult()
    {
        // Arrange
        var fin = Fin.Succ(Some("test value"));
        var mockLogger = new Mock<ILogger>();

        // Act
        var result = fin.MatchToResult(logger: mockLogger.Object);

        // Assert
        Assert.IsType<ObjectResult>(result);
        var objectResult = (ObjectResult)result;
        Assert.Equal("test value", objectResult.Value);
        Assert.Equal(200, objectResult.StatusCode);

        // Verify that no logging occurred for successful results
        mockLogger.Verify(
            x => x.Log(
                It.IsAny<LogLevel>(),
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Never);
    }

    [Fact]
    public void WhenMatchToResultOptionWithNoneValue_ShouldReturnNotFound()
    {
        // Arrange
        var fin = Fin.Succ(Option<string>.None);
        var mockLogger = new Mock<ILogger>();

        // Act
        var result = fin.MatchToResult(logger: mockLogger.Object);

        // Assert
        Assert.IsType<NotFoundResult>(result);

        // Verify that no logging occurred for None results
        mockLogger.Verify(
            x => x.Log(
                It.IsAny<LogLevel>(),
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Never);
    }
}