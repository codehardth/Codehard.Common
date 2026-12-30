namespace Codehard.Functional.AspNetCore;

/// <summary>
/// Maps application errors to HTTP responses at the MVC boundary.
/// Explicit <see cref="HttpResultError"/> values bypass this mapper.
/// </summary>
public interface IHttpErrorMapper
{
    /// <summary>
    /// Returns a response for a known error, or <see langword="null"/> to use
    /// the default HTTP 500 response with the original error as its inner error.
    /// </summary>
    IActionResult? Map(Error error);
}
