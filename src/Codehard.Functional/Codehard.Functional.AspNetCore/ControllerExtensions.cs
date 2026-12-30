using Codehard.Functional.Logger;
using Microsoft.AspNetCore.Http;

namespace Codehard.Functional.AspNetCore;

/// <summary>
/// Provides extension methods for converting functional results into ASP.NET Core action results.
/// </summary>
public static class ControllerExtensions
{
    private static IActionResult MapToActionResult<T>(HttpStatusCode statusCode, T result)
    {
        return
            result switch
            {
                IActionResult ar => ar,
                Unit => new StatusCodeResult((int)statusCode),
                _ => new ObjectResult(result)
                {
                    StatusCode = (int)statusCode,
                },
            };
    }

    private static IActionResult MapErrorToActionResult(Error err)
    {
        return
            err switch
            {
                HttpResultError hre => new ErrorWrapperActionResult(hre),
                _ => new ErrorWrapperActionResult(
                    HttpResultError.New(
                        Enum.IsDefined(typeof(HttpStatusCode), err.Code)
                            ? (HttpStatusCode)err.Code
                            : HttpStatusCode.InternalServerError,
                        err.Message,
                        inner: err)),
            };
    }

    /// <summary>
    /// Matches a Fin of <typeparamref name="T"/> into an <see cref="IActionResult"/>.
    /// </summary>
    /// <typeparam name="T">The type of the successful result.</typeparam>
    /// <param name="fin">The <see cref="Fin{T}"/> to match.</param>
    /// <param name="successStatusCode">The HTTP status code to return on success.</param>
    /// <param name="logger">An optional <see cref="ILogger"/> instance used for logging.</param>
    /// <returns>An <see cref="IActionResult"/> that represents the result of matching <paramref name="fin"/>.</returns>
    public static IActionResult MatchToResult<T>(
        this Fin<T> fin,
        HttpStatusCode successStatusCode = HttpStatusCode.OK,
        ILogger? logger = default)
    {
        return fin
            .Match(
                res => MapToActionResult(successStatusCode, res),
                err =>
                {
                    switch (err)
                    {
                        case HttpResultError hre:
                            logger?.Log(hre);
                            return MapErrorToActionResult(hre);
                        default:
                            logger?.Log(err, exceptionHandler: WebApiExceptionHandler.Handle);
                            return MapErrorToActionResult(err);
                    }
                });
    }

    /// <summary>
    /// Match a Fin of Option <typeparamref name="T"/> into IActionResult.
    /// When option is none the NotFound status is returned.
    /// </summary>
    public static IActionResult MatchToResult<T>(
        this Fin<Option<T>> fin,
        HttpStatusCode successStatusCode = HttpStatusCode.OK,
        ILogger? logger = default)
    {
        return fin
            .Match(
                resOpt => resOpt
                    .Match(
                        Some: res => MapToActionResult(successStatusCode, res),
                        None: new NotFoundResult()),
                err =>
                {
                    switch (err)
                    {
                        case HttpResultError hre:
                            logger?.Log(hre);
                            return MapErrorToActionResult(hre);
                        default:
                            logger?.Log(err, exceptionHandler: WebApiExceptionHandler.Handle);
                            return MapErrorToActionResult(err);
                    }
                });
    }
    
    /// <summary>
    /// Run the effect synchronously and map its outcome to an action result.
    /// </summary>
    /// <remarks>Effect resources are disposed before ASP.NET Core executes the result.</remarks>
    public static IActionResult RunToResult<T>(
        this Eff<T> eff,
        HttpStatusCode successStatusCode = HttpStatusCode.OK,
        ILogger? logger = default)
    {
        using var env = EnvIO.New();

        return eff
            .Run(env)
            .MatchToResult(
                successStatusCode: successStatusCode,
                logger: logger);
    }
    
    /// <summary>
    /// Run the effect asynchronously and map its outcome to an action result.
    /// </summary>
    /// <remarks>Effect resources are disposed before ASP.NET Core executes the result.</remarks>
    public static async Task<IActionResult> RunToResultAsync<T>(
        this Eff<T> eff,
        HttpStatusCode successStatusCode = HttpStatusCode.OK,
        ILogger? logger = default,
        CancellationToken cancellationToken = default)
    {
        using var env = EnvIO.New(token: cancellationToken);
        var fin = await eff.RunAsync(env);
        
        return
            fin.MatchToResult(
                successStatusCode: successStatusCode,
                logger: logger);
    }

    /// <summary>
    /// Run an effect whose action result needs its resources while writing the response.
    /// </summary>
    /// <remarks>
    /// ASP.NET Core disposes the effect environment when the request finishes.
    /// Use RequestAborted for streaming work. When MVC owns the stream (for example,
    /// FileStreamResult), avoid registering the same stream for disposal with the effect.
    /// </remarks>
    public static async Task<IActionResult> RunToStreamingResultAsync<T>(
        this Eff<T> eff,
        HttpContext httpContext,
        ILogger? logger = default)
        where T : IActionResult
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        var env = EnvIO.New(token: httpContext.RequestAborted);
        try
        {
            // Transfer ownership before running the effect, including its failure path.
            httpContext.Response.RegisterForDispose(env);
        }
        catch
        {
            env.Dispose();
            throw;
        }

        var fin = await eff.RunAsync(env);
        return fin.MatchToResult(logger: logger);
    }
}
