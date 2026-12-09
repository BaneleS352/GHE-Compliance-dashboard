using Backend.Database;
using Backend.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Tests.Unit;

[Category("Unit")]
public sealed class ExceptionMappingMiddlewareTests
{
    [TestCase(400, "invalid_request")]
    [TestCase(401, "unauthenticated_identity")]
    [TestCase(403, "admin_only")]
    [TestCase(404, "declaration_not_found")]
    [TestCase(409, "stale_write")]
    [TestCase(429, "rate_limited")]
    [TestCase(502, "upstream_failure")]
    [TestCase(503, "temporarily_unavailable")]
    public async Task Domain_rejections_map_status_and_stable_code(int status, string code)
    {
        var (context, body) = await InvokeAsync(_ =>
            throw new DomainException(status, code, "Safe client message"));

        using var document = System.Text.Json.JsonDocument.Parse(body);
        Assert.Multiple(() =>
        {
            Assert.That(context.Response.StatusCode, Is.EqualTo(status));
            Assert.That(document.RootElement.GetProperty("error").GetString(), Is.EqualTo("Safe client message"));
            Assert.That(document.RootElement.GetProperty("code").GetString(), Is.EqualTo(code));
            Assert.That(context.Response.Headers["X-Request-Id"].ToString(), Is.EqualTo(context.TraceIdentifier));
        });
    }

    [Test]
    public async Task Unexpected_failures_stay_generic_with_an_internal_code()
    {
        var (context, body) = await InvokeAsync(_ =>
            throw new InvalidOperationException("secret connection string"));

        using var document = System.Text.Json.JsonDocument.Parse(body);
        Assert.Multiple(() =>
        {
            Assert.That(context.Response.StatusCode, Is.EqualTo(StatusCodes.Status500InternalServerError));
            Assert.That(document.RootElement.GetProperty("error").GetString(), Is.EqualTo("Internal server error"));
            Assert.That(document.RootElement.GetProperty("code").GetString(), Is.EqualTo("internal_error"));
            Assert.That(body, Does.Not.Contain("secret connection string"));
        });
    }

    [Test]
    public async Task Oversized_requests_map_to_a_payload_code()
    {
        var (context, body) = await InvokeAsync(_ =>
            throw new BadHttpRequestException("too big", StatusCodes.Status413PayloadTooLarge));

        using var document = System.Text.Json.JsonDocument.Parse(body);
        Assert.Multiple(() =>
        {
            Assert.That(context.Response.StatusCode, Is.EqualTo(StatusCodes.Status413PayloadTooLarge));
            Assert.That(document.RootElement.GetProperty("code").GetString(), Is.EqualTo("request_too_large"));
        });
    }

    [Test]
    public async Task Failing_logging_provider_does_not_replace_the_sanitized_error_response()
    {
        var context = new DefaultHttpContext();
        using var body = new MemoryStream();
        context.Response.Body = body;
        var middleware = new ExceptionMappingMiddleware(
            _ => throw new InvalidOperationException("boom"),
            new ThrowingLogger());

        await middleware.InvokeAsync(context);

        Assert.Multiple(() =>
        {
            Assert.That(context.Response.StatusCode, Is.EqualTo(StatusCodes.Status500InternalServerError));
            Assert.That(context.Response.Headers["X-Request-Id"].ToString(), Is.EqualTo(context.TraceIdentifier));
        });
        body.Position = 0;
        using var document = await System.Text.Json.JsonDocument.ParseAsync(body);
        Assert.That(document.RootElement.GetProperty("error").GetString(), Is.EqualTo("Internal server error"));
    }

    private static async Task<(HttpContext Context, string Body)> InvokeAsync(RequestDelegate next)
    {
        var context = new DefaultHttpContext();
        using var body = new MemoryStream();
        context.Response.Body = body;
        var middleware = new ExceptionMappingMiddleware(next, new SilentLogger());
        await middleware.InvokeAsync(context);
        body.Position = 0;
        using var reader = new StreamReader(body);
        return (context, await reader.ReadToEndAsync());
    }

    private sealed class SilentLogger : ILogger<ExceptionMappingMiddleware>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => false;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
        }
    }

    private sealed class ThrowingLogger : ILogger<ExceptionMappingMiddleware>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            throw new InvalidOperationException("logging provider unavailable");
    }
}
