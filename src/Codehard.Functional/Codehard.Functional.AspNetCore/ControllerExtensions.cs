using Codehard.Functional.Logger;
using Microsoft.AspNetCore.Http;

namespace Codehard.Functional.AspNetCore;

using System.Runtime.CompilerServices;

/// <summary>
/// Provides extension methods for converting functional results into ASP.NET Core action results.
/// </summary>
/// <remarks>
/// A successful Option returns its value or HTTP 404 for None. Only explicit
/// <see cref="HttpResultError"/> values supply a status. Other failures return
/// HTTP 500 unless handled by an <see cref="IHttpErrorMapper"/>.
/// </remarks>
public static class ControllerExtensions
{
    private static IActionResult MapSuccess<T>(HttpStatusCode statusCode, T result)
    {
        // Generic Eff<T> callers cannot select the Fin<Option<A>> overload at compile time.
        // Unwrap only the declared outer Option, leaving ordinary object payloads intact.
        if (result is IOptional option && typeof(T).IsGenericType &&
            typeof(T).GetGenericTypeDefinition() == typeof(Option<>))
        {
            return option.MatchUntyped<IActionResult>(
                value => MapToActionResult(statusCode, value),
                () => new NotFoundResult());
        }

        return MapToActionResult(statusCode, result);
    }

    private static IActionResult MapToActionResult(HttpStatusCode statusCode, object? result)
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

    private static IActionResult MapErrorToActionResult(Error error, IHttpErrorMapper? errorMapper, ILogger? logger)
    {
        if (error is HttpResultError httpError)
        {
            logger?.Log(httpError);
            return new ErrorWrapperActionResult(httpError);
        }

        logger?.Log(error, exceptionHandler: WebApiExceptionHandler.Handle);
        return errorMapper?.Map(error) ?? new ErrorWrapperActionResult(
            HttpResultError.New(HttpStatusCode.InternalServerError, error.Message, inner: error));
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
        ILogger? logger = default) =>
        fin.MatchToResult(errorMapper: null, successStatusCode, logger);

    /// <summary>
    /// Maps a successful option to its value or HTTP 404 for None.
    /// </summary>
    public static IActionResult MatchToResult<T>(
        this Fin<Option<T>> fin,
        HttpStatusCode successStatusCode = HttpStatusCode.OK,
        ILogger? logger = default) =>
        fin.MatchToResult(errorMapper: null, successStatusCode, logger);

    /// <summary>
    /// Maps a result with an application-specific error mapper. Unmapped errors return HTTP 500.
    /// </summary>
    // Keep positional default arguments bound to the existing status-code overloads.
    [OverloadResolutionPriority(-1)]
    public static IActionResult MatchToResult<T>(
        this Fin<T> fin,
        IHttpErrorMapper? errorMapper,
        HttpStatusCode successStatusCode = HttpStatusCode.OK,
        ILogger? logger = default) =>
        fin.Match(
            value => MapSuccess(successStatusCode, value),
            error => MapErrorToActionResult(error, errorMapper, logger));

    /// <summary>
    /// Run the effect synchronously and map its outcome to an action result.
    /// </summary>
    /// <remarks>Effect resources are disposed before ASP.NET Core executes the result.</remarks>
    public static IActionResult RunToResult<T>(
        this Eff<T> eff,
        HttpStatusCode successStatusCode = HttpStatusCode.OK,
        ILogger? logger = default) =>
        eff.RunToResult(errorMapper: null, successStatusCode, logger);

    /// <summary>
    /// Runs the effect synchronously with an application-specific error mapper.
    /// </summary>
    /// <remarks>Effect resources are disposed before ASP.NET Core executes the result.</remarks>
    [OverloadResolutionPriority(-1)]
    public static IActionResult RunToResult<T>(
        this Eff<T> eff,
        IHttpErrorMapper? errorMapper,
        HttpStatusCode successStatusCode = HttpStatusCode.OK,
        ILogger? logger = default)
    {
        using var env = EnvIO.New();

        return eff
            .Run(env)
            .MatchToResult(
                errorMapper: errorMapper,
                successStatusCode: successStatusCode,
                logger: logger);
    }

    /// <summary>
    /// Run the effect asynchronously and map its outcome to an action result.
    /// </summary>
    /// <remarks>Effect resources are disposed before ASP.NET Core executes the result.</remarks>
    public static Task<IActionResult> RunToResultAsync<T>(
        this Eff<T> eff,
        HttpStatusCode successStatusCode = HttpStatusCode.OK,
        ILogger? logger = default,
        CancellationToken cancellationToken = default) =>
        eff.RunToResultAsync(errorMapper: null, successStatusCode, logger, cancellationToken);

    /// <summary>
    /// Runs the effect asynchronously with an application-specific error mapper.
    /// </summary>
    /// <remarks>Effect resources are disposed before ASP.NET Core executes the result.</remarks>
    [OverloadResolutionPriority(-1)]
    public static async Task<IActionResult> RunToResultAsync<T>(
        this Eff<T> eff,
        IHttpErrorMapper? errorMapper,
        HttpStatusCode successStatusCode = HttpStatusCode.OK,
        ILogger? logger = default,
        CancellationToken cancellationToken = default)
    {
        using var env = EnvIO.New(token: cancellationToken);
        var fin = await eff.RunAsync(env);

        return
            fin.MatchToResult(
                errorMapper: errorMapper,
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
