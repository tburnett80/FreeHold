using FreeHold.Core.Accessors;

namespace FreeHold.Api.Http;

public static class ErrorStatusCodes
{
    /// <summary>Chooses the response status for an unhandled exception. Its details are never sent.</summary>
    public static int Select(Exception exception) => exception switch
    {
        BadHttpRequestException badRequest => badRequest.StatusCode,
        DataStoreException => StatusCodes.Status503ServiceUnavailable,
        _ => StatusCodes.Status500InternalServerError,
    };
}
