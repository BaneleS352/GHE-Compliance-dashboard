using System.Diagnostics;

namespace Backend.Hosting;

public sealed class RequestContextMiddleware(
    RequestDelegate next,
    ILogger<RequestContextMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var requestId = Guid.NewGuid().ToString("D");
        context.TraceIdentifier = requestId;
        context.Response.Headers["X-Request-Id"] = requestId;

        var started = Stopwatch.GetTimestamp();
        try
        {
            await next(context);
        }
        finally
        {
            logger.LogInformation(
                "HTTP {Method} {StatusCode} completed in {ElapsedMilliseconds} ms RequestId={RequestId}",
                context.Request.Method,
                context.Response.StatusCode,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                requestId);
        }
    }
}
