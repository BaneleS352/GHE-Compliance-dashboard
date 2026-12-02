using System.Threading.RateLimiting;
using Backend.Authentication;
using Backend.Contracts;
using Backend.Database;
using Backend.Hosting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.OpenApi.Models;

var migrationJobRequested = args.Contains("--migrate", StringComparer.Ordinal);
var hostArgs = migrationJobRequested
    ? args.Where(argument => !string.Equals(argument, "--migrate", StringComparison.Ordinal)).ToArray()
    : args;
var builder = WebApplication.CreateBuilder(hostArgs);

if (migrationJobRequested)
{
    builder.Services.AddPostgresDataSource(builder.Configuration, builder.Environment, isRequired: true);
    var migrationApp = builder.Build();

    try
    {
        var dataSource = migrationApp.Services.GetRequiredService<Npgsql.NpgsqlDataSource>();
        await PostgresMigrationRunner.RunAsync(dataSource, migrationApp.Logger, CancellationToken.None);
    }
    catch (Exception exception)
    {
        var failure = exception is MigrationJobException
            ? exception.Message
            : exception.GetType().Name;
        migrationApp.Logger.LogError("PostgreSQL migration job failed ({Failure}).", failure);
        Console.Error.WriteLine("PostgreSQL migration job failed. Review the sanitized server logs.");
        Environment.ExitCode = 1;
    }
    finally
    {
        await migrationApp.DisposeAsync();
    }

    return;
}

var rateLimits = new RateLimitSettings(
    PositiveIntegerSetting(builder.Configuration, "RATE_LIMIT_MAX", 1_000),
    PositiveIntegerSetting(builder.Configuration, "RATE_LIMIT_AUTH_MAX", 120),
    PositiveIntegerSetting(builder.Configuration, "RATE_LIMIT_UPLOAD_MAX", 120));
var corsOrigins = ReadCorsOrigins(builder.Configuration, builder.Environment.IsDevelopment());

builder.Services.AddControllers()
    .ConfigureApiBehaviorOptions(options =>
    {
        options.InvalidModelStateResponseFactory = _ =>
            new Microsoft.AspNetCore.Mvc.BadRequestObjectResult(new { error = "Invalid request" });
    });
builder.Services.AddGheOidcBearer(builder.Configuration, builder.Environment);
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddPostgresDataSource(builder.Configuration, builder.Environment);
builder.Services.AddScoped<ICurrentUserResolver, CurrentUserResolver>();
builder.Services.AddScoped<IUserLookup, UserLookupService>();
builder.Services.AddScoped<IUserService, UserService>();
builder.Services.AddScoped<SecurityUserProjection>();

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddOpenApi(options =>
    {
        options.DocumentName = "backend";
        options.Title = "GHE Compliance Dashboard API";
        options.Description = "GHE Compliance Dashboard .NET 10 Backend API";
        options.Version = "v1";
    });
}

builder.Services.AddCors(options => options.AddPolicy("Spa", policy =>
{
    if (corsOrigins.Length > 0)
    {
        policy.WithOrigins(corsOrigins);
    }

    policy.AllowAnyHeader()
        .AllowAnyMethod()
        .WithExposedHeaders("X-Request-Id");
}));

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        await context.HttpContext.Response.WriteAsJsonAsync(
            new { error = "Too many requests. Please try again later." },
            cancellationToken);
    };

    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        IpPartition(context, rateLimits.Global, TimeSpan.FromMinutes(15)));
    options.AddPolicy("auth", context => IpPartition(context, rateLimits.Auth, TimeSpan.FromMinutes(1)));
    options.AddPolicy("upload", context => IpPartition(context, rateLimits.Upload, TimeSpan.FromMinutes(1)));
    options.AddPolicy("local-auth", context => IpPartition(context, 10, TimeSpan.FromMinutes(15)));
});

builder.Services.Configure<FormOptions>(options =>
    options.MultipartBodyLengthLimit = 10 * 1024 * 1024);
builder.WebHost.ConfigureKestrel(options =>
    options.Limits.MaxRequestBodySize = 11 * 1024 * 1024);

var app = builder.Build();

app.UseMiddleware<RequestContextMiddleware>();
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["X-Frame-Options"] = "DENY";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        return Task.CompletedTask;
    });

    await next();
});

app.UseExceptionHandler(new ExceptionHandlerOptions
{
    SuppressDiagnosticsCallback = _ => true,
});

if (app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
    app.MapOpenApi().AllowAnonymous();
}

app.UseRouting();
app.UseCors("Spa");
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/api/health", () => Results.Ok(new
{
    status = "ok",
    timestamp = DateTimeOffset.UtcNow,
})).AllowAnonymous();

app.MapControllers();
app.MapFallback(async context =>
{
    context.Response.StatusCode = StatusCodes.Status404NotFound;
    await context.Response.WriteAsJsonAsync(new { error = "Not found" }).AllowAnonymous();
});

app.Run();

static int PositiveIntegerSetting(IConfiguration configuration, string name, int defaultValue)
{
    var configured = configuration[name];
    if (string.IsNullOrWhiteSpace(configured))
        return defaultValue;

    if (!int.TryParse(configured, out var value) || value <= 0)
        throw new InvalidOperationException($"{name} must be a positive integer.");

    return value;
}

static string[] ReadCorsOrigins(IConfiguration configuration, bool isDevelopment)
{
    var configured = configuration["CORS_ORIGIN"];
    if (string.IsNullOrWhiteSpace(configured))
        return isDevelopment
            ? ["http://localhost:5173", "http://localhost:3000"]
            : [];

    var origins = configured.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    foreach (var origin in origins)
    {
        if (origin.Contains('*') ||
            !Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrEmpty(uri.Host) ||
            uri.UserInfo.Length > 0 ||
            uri.AbsolutePath != "/" ||
            uri.Query.Length > 0 ||
            uri.Fragment.Length > 0)
        {
            throw new InvalidOperationException("CORS_ORIGIN must contain comma-separated HTTP(S) origins without paths or credentials.");
        }
    }

    return origins;
}

static RateLimitPartition<string> IpPartition(HttpContext context, int permits, TimeSpan window)
{
    var key = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
    {
        PermitLimit = permits,
        Window = window,
        QueueLimit = 0,
        AutoReplenishment = true,
    });
}

static bool IsSmallJsonOrFormRequest(string? contentType) =>
    contentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) == true ||
    contentType?.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) == true;

internal sealed record RateLimitSettings(int Global, int Auth, int Upload);