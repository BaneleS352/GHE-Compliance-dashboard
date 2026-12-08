using Backend.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Tests.Unit;

[Category("Unit")]
public sealed class ExceptionMappingMiddlewareTests
{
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
