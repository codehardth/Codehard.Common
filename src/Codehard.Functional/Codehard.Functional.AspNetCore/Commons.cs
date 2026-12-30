namespace Codehard.Functional.AspNetCore;

/// <summary>
/// Provides common extension methods for handling errors and mapping failures to HTTP result errors.
/// </summary>
public static class Commons
{
    /// <summary>
    /// Combines messages into a domain error. The code does not select an HTTP status.
    /// </summary>
    public static Error Flatten(this Seq<Error> errors, int errorCode, char sep = '\n')
        => Error.New(errorCode, JoinMessages(errors, sep));

    /// <summary>
    /// Combines messages into an error with an explicit HTTP response status.
    /// </summary>
    [System.Runtime.CompilerServices.OverloadResolutionPriority(-1)]
    public static HttpResultError Flatten(this Seq<Error> errors, HttpStatusCode statusCode, char sep = '\n')
        => HttpResultError.New(statusCode, JoinMessages(errors, sep));

    private static string JoinMessages(Seq<Error> errors, char sep)
        => string.Join(sep, errors.Map(e => e.Message));

    internal static Eff<A> MapFailToHttpResultError<A>(
        this Eff<A> ma,
        HttpStatusCode code,
        Option<string> errorCode = default,
        Option<string> messageOpt = default,
        Option<object> data = default,
        bool @override = true)
        => ma.MapFail(err =>
        {
            var message = messageOpt.IfNone(code.ToString);
            
            return
                err switch
                {
                    HttpResultError hre when !@override => hre,
                    _ => 
                        HttpResultError.New(
                            code, message, errorCode, data, err),
                };
        });
    
    internal static Eff<A> MapFailToHttpResultError<A>(
        this Eff<A> ma,
        HttpStatusCode code,
        Func<Error, string> messageFunc,
        Option<string> errorCode = default,
        Option<object> data = default,
        bool @override = true)
        => ma.MapFail(err =>
        {
            return
                err switch
                {
                    HttpResultError hre when !@override => hre,
                    _ => 
                        HttpResultError.New(
                            code,
                            messageFunc(err),
                            errorCode,
                            data,
                            err),
                };
        });
}