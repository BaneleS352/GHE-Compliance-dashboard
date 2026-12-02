namespace Backend.Hosting;

/// <summary>
/// Centralized exception mapping: domain rejections carry a client-safe
/// message and stable status; everything else is a sanitized 500. Logs
/// contain only the machine-readable code/exception type and request ID —
/// never exception detail or request content (plan §6 security baseline).
/// </summary>
public sealed class ExceptionMappingMiddleware(
    RequestDelegate next,
    ILogger<ExceptionMappingMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext httpContext)
    {
        try
        {
            await next(httpContext);
        }
        catch (Exception exception) when (!httpContext.Response.HasStarted)
        {
            var statusCode = StatusCodes.Status500InternalServerError;
            string error;

            if (exception is Database.DomainException domain)
            {
                logger.LogWarning(
                    "Domain rejection {ErrorCode} RequestId={RequestId}",
                    domain.ErrorCode,
                    httpContext.TraceIdentifier);
                statusCode = domain.StatusCode;
                error = domain.Message;
            }
            else
            {
                logger.LogError(
                    "Unhandled request exception {ExceptionType} RequestId={RequestId}",
                    exception.GetType().Name,
                    httpContext.TraceIdentifier);

                if (exception is BadHttpRequestException badRequest &&
                    badRequest.StatusCode is >= 400 and <= 599)
                {
                    statusCode = badRequest.StatusCode;
                }

                error = statusCode switch
                {
                    StatusCodes.Status413PayloadTooLarge => "Request too large",
                    >= 400 and < 500 => "Invalid request",
                    _ => "Internal server error",
                };
            }

            httpContext.Response.Clear();
            httpContext.Response.StatusCode = statusCode;
            httpContext.Response.Headers["X-Request-Id"] = httpContext.TraceIdentifier;
            await httpContext.Response.WriteAsJsonAsync(new { error }, httpContext.RequestAborted);
        }
    }
}
