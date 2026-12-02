using Microsoft.AspNetCore.Diagnostics;

namespace Backend.Hosting;

public sealed class ApiExceptionHandler(
    ILogger<ApiExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        logger.LogError(
            "Unhandled request exception {ExceptionType} RequestId={RequestId}",
            exception.GetType().Name,
            httpContext.TraceIdentifier);

        if (httpContext.Response.HasStarted)
        {
            return false;
        }

        var statusCode = exception is BadHttpRequestException badRequest
            ? badRequest.StatusCode
            : StatusCodes.Status500InternalServerError;
        if (statusCode is < 400 or > 599)
        {
            statusCode = StatusCodes.Status500InternalServerError;
        }

        var error = statusCode switch
        {
            StatusCodes.Status413PayloadTooLarge => "Request too large",
            >= 400 and < 500 => "Invalid request",
            _ => "Internal server error",
        };

        httpContext.Response.Clear();
        httpContext.Response.StatusCode = statusCode;
        httpContext.Response.Headers["X-Request-Id"] = httpContext.TraceIdentifier;
        await httpContext.Response.WriteAsJsonAsync(new { error }, cancellationToken);
        return true;
    }
}
