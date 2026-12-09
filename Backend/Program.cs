using System.Threading.RateLimiting;
using Backend.Authentication;
using Backend.Database;
using Backend.Hosting;
using Backend.Security;
using Backend.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;

var migrationJobRequested = args.Contains("--migrate", StringComparer.Ordinal);
var hostArgs = migrationJobRequested
    ? args.Where(argument => !string.Equals(argument, "--migrate", StringComparison.Ordinal)).ToArray()
    : args;
var builder = WebApplication.CreateBuilder(hostArgs);

// Explicit provider selection: Development must not require write access to
// the Windows ".NET Runtime" Event Log source, and provider failures must not
// obscure request failures. Production keeps console output plus the Windows
// Event Log when the OS provides it.
builder.Logging.ClearProviders();
if (builder.Environment.IsDevelopment())
{
    builder.Logging.AddSimpleConsole();
    builder.Logging.AddDebug();
}
else
{
    builder.Logging.AddConsole();
    if (OperatingSystem.IsWindows())
    {
        builder.Logging.AddEventLog();
    }
}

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

// Staff/HIS and SMTP configuration are validated before the host starts.
// Malformed branch mappings are always rejected; an enabled HIS integration
// requires at least one mapping. Implicit SMTP TLS is retired (STARTTLS only).
var staffBranchMap = StaffOrganizationMap.Parse(builder.Configuration[StaffOrganizationMap.SettingName]);
if (string.Equals(builder.Configuration["STAFF_PROFILE_SYNC_ENABLED"], "true", StringComparison.OrdinalIgnoreCase) &&
    staffBranchMap.Count == 0)
{
    throw new InvalidOperationException(
        "STAFF_BRANCH_ORG_MAP is required when STAFF_PROFILE_SYNC_ENABLED is true.");
}

if (string.Equals(builder.Configuration["SMTP_SECURE"], "true", StringComparison.OrdinalIgnoreCase))
{
    throw new InvalidOperationException(
        "SMTP_SECURE=true (implicit TLS) is not supported; use STARTTLS on port 587/25.");
}

if (string.Equals(builder.Configuration["SMTP_PORT"], "465", StringComparison.Ordinal))
{
    throw new InvalidOperationException(
        "SMTP_PORT=465 requires implicit TLS, which is not supported; use STARTTLS on port 587/25.");
}

var rateLimits = new RateLimitSettings(
    PositiveIntegerSetting(builder.Configuration, "RATE_LIMIT_MAX", 1_000),
    PositiveIntegerSetting(builder.Configuration, "RATE_LIMIT_AUTH_MAX", 120),
    PositiveIntegerSetting(builder.Configuration, "RATE_LIMIT_UPLOAD_MAX", 120));
var corsOrigins = ReadCorsOrigins(builder.Configuration, builder.Environment.IsDevelopment());

builder.Services.AddControllers()
    .ConfigureApiBehaviorOptions(options =>
    {
        // The Node-era `error` text stays the client contract; `code` and the
        // field-level `details` are additive guidance for correctable input
        // (model-state messages never include submitted values).
        options.InvalidModelStateResponseFactory = context =>
            new Microsoft.AspNetCore.Mvc.BadRequestObjectResult(new
            {
                error = "Invalid request",
                code = "invalid_request",
                details = context.ModelState
                    .Where(entry => entry.Value?.Errors.Count > 0)
                    .ToDictionary(
                        entry => entry.Key,
                        entry => entry.Value!.Errors
                            .Select(error => string.IsNullOrWhiteSpace(error.ErrorMessage)
                                ? "Invalid value"
                                : error.ErrorMessage)
                            .ToArray()),
            });
    });
builder.Services.AddGheOidcBearer(builder.Configuration, builder.Environment);
builder.Services.AddPostgresDataSource(builder.Configuration, builder.Environment);
builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient();
// Graph and HIS calls must never follow redirects: the sync service treats a
// redirect as an error (anti-SSRF boundary), which is only observable when the
// handler does not follow it first.
builder.Services.AddHttpClient("Graph").ConfigurePrimaryHttpMessageHandler(
    () => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient("HIS").ConfigurePrimaryHttpMessageHandler(
    () => new HttpClientHandler { AllowAutoRedirect = false });

builder.Services.AddSingleton<SmtpEmailSender>();
builder.Services.AddSingleton<IEmailSender>(sp => sp.GetRequiredService<SmtpEmailSender>());
builder.Services.AddSingleton<WorkerStatusRegistry>();
builder.Services.AddSingleton<Backend.Authentication.LocalAuthAttemptLimiter>();
builder.Services.AddAttachmentStorage(builder.Configuration, builder.Environment);
if (AttachmentStorageRegistration.IsPostgresConfigured(builder.Configuration))
{
    // Npgsql-backed domain services depend on the registered pooled data
    // source; in a database-less Development run they are deliberately absent
    // so host validation does not fail on services that cannot construct.
    builder.Services.AddScoped<ICurrentUserContext, CurrentUserContext>();
    builder.Services.AddScoped<IUserLookup, UserLookupService>();
    builder.Services.AddScoped<StaffProfileSyncService>();
    builder.Services.AddScoped<HisStaffProvisioningService>();
    builder.Services.AddScoped<LocalAuthService>();
    builder.Services.AddScoped<AdminConfigService>();
    builder.Services.AddScoped<AdminUserService>();
    builder.Services.AddScoped<WorkflowRuleService>();
    builder.Services.AddScoped<ReportService>();
    builder.Services.AddScoped<DocumentProtectionService>();
    builder.Services.AddScoped<DeclarationService>();
    builder.Services.AddScoped<WorkflowService>();
    builder.Services.AddScoped<FileService>();
    builder.Services.AddHostedService<AttachmentCleanupWorker>();
    builder.Services.AddHostedService<EmailOutboxWorker>();
}

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddOpenApi(OpenApiConfiguration.Configure);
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
            new { error = "Too many requests. Please try again later.", code = "rate_limited" },
            cancellationToken);
    };

    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        IpPartition(context, rateLimits.Global, TimeSpan.FromMinutes(15)));
    options.AddPolicy("auth", context => IpPartition(context, rateLimits.Auth, TimeSpan.FromMinutes(1)));
    options.AddPolicy("upload", context => IpPartition(context, rateLimits.Upload, TimeSpan.FromMinutes(1)));
    // Local employee auth uses its own bucket/reset-aware limiter
    // (LocalAuthAttemptLimiter) instead of a shared rate-limit policy.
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

// Centralized exception mapping logs only sanitized codes/types and never
// exposes exception detail; domain rejections map to stable statuses/bodies.
app.UseMiddleware<ExceptionMappingMiddleware>();

if (app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
    app.MapOpenApi().AllowAnonymous();
    app.MapGet("/swagger", async (HttpContext context) =>
    {
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.WriteAsync("""
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8" />
          <meta name="viewport" content="width=device-width, initial-scale=1" />
          <title>GHE Compliance API</title>
          <link rel="stylesheet" href="https://unpkg.com/swagger-ui-dist@5.18.2/swagger-ui.css" />
        </head>
        <body>
          <div id="swagger-ui"></div>
          <script src="https://unpkg.com/swagger-ui-dist@5.18.2/swagger-ui-bundle.js"></script>
          <script>
            window.onload = () => SwaggerUIBundle({ url: '/openapi/v1.json', dom_id: '#swagger-ui' });
          </script>
        </body>
        </html>
        """);
    }).AllowAnonymous();
}

// JSON and URL-encoded bodies are capped at 1 MiB; multipart keeps the
// separate 10 MiB file/protected-document bound (Node host contract).
app.Use(async (context, next) =>
{
    var requestBodyLimit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
    if (requestBodyLimit is { IsReadOnly: false } &&
        IsSmallJsonOrFormRequest(context.Request.ContentType))
    {
        requestBodyLimit.MaxRequestBodySize = 1024 * 1024;
    }

    await next();
});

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

// Aggregate worker health (no queue payloads, addresses, or storage
// references) plus the names of firing alert rules. Liveness stays at
// /api/health; this endpoint lets operators distinguish idle, degraded, and
// disabled background workers.
app.MapGet("/api/health/workers", (WorkerStatusRegistry registry) =>
{
    var workers = registry.Snapshot();
    return Results.Ok(new
    {
        workers,
        alerts = WorkerAlertRules.EvaluateAll(workers, DateTimeOffset.UtcNow),
    });
}).AllowAnonymous();

app.MapControllers();
RequestDelegate notFoundHandler = async context =>
{
    context.Response.StatusCode = StatusCodes.Status404NotFound;
    await context.Response.WriteAsJsonAsync(new { error = "Not found", code = "not_found" });
};
app.MapFallback(notFoundHandler).AllowAnonymous();

// Structured lifecycle events (the request log already carries method,
// status, elapsed time, and the request ID without the URL).
app.Lifetime.ApplicationStarted.Register(() =>
    app.Logger.LogInformation(
        "Host started Environment={Environment}", app.Environment.EnvironmentName));
app.Lifetime.ApplicationStopping.Register(() =>
    app.Logger.LogInformation("Host stopping"));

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

public partial class Program
{
    // Exposed for WebApplicationFactory-based API tests.
}

internal static class AttachmentStorageRegistration
{
    /// <summary>True when a runtime PostgreSQL connection is configured; the
    /// outbox workers depend on the registered data source and must not
    /// resolve when Development runs without a database.</summary>
    public static bool IsPostgresConfigured(IConfiguration configuration) =>
        !string.IsNullOrWhiteSpace(
            configuration.GetConnectionString("Postgres") ?? configuration["DATABASE_URL"]);

    /// <summary>Registers the Azurite attachment storage adapter only when an
    /// endpoint/connection string is configured. Production storage provider
    /// remains a deployment decision (plan §Phase 8).</summary>
    public static IServiceCollection AddAttachmentStorage(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var connectionString =
            configuration.GetConnectionString("Azurite") ?? configuration["AZURITE_CONNECTION_STRING"];
        var containerName = configuration["AZURITE_CONTAINER"] ?? "ghe-attachments";

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            if (environment.IsDevelopment())
            {
                // Storage unconfigured in Development: register a stand-in so
                // the host (and its workers) start cleanly; upload/download
                // fail with a clear configuration error at use time.
                services.AddSingleton<Backend.Integrations.IAttachmentStorage, Backend.Integrations.NullAttachmentStorage>();
                return services;
            }

            throw new InvalidOperationException(
                "Azurite connection configuration is required outside Development until a production storage provider is configured.");
        }

        services.AddSingleton<Azure.Storage.Blobs.BlobServiceClient>(_ =>
            new Azure.Storage.Blobs.BlobServiceClient(connectionString));
        // Container creation is deferred to first use and best-effort: a
        // missing/unreachable Azurite at host startup must not crash the
        // API (the cleanup worker and upload paths create the container on
        // demand and tolerate transient absence).
        services.AddSingleton<Azure.Storage.Blobs.BlobContainerClient>(sp =>
        {
            var serviceClient = sp.GetRequiredService<Azure.Storage.Blobs.BlobServiceClient>();
            return serviceClient.GetBlobContainerClient(containerName);
        });
        services.AddSingleton<Backend.Integrations.IAttachmentStorage, Backend.Integrations.AzuriteAttachmentStorage>();
        return services;
    }
}

internal sealed record RateLimitSettings(int Global, int Auth, int Upload);
