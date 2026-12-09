namespace Backend.Hosting;

/// <summary>
/// Centralized exception mapping: domain rejections carry a client-safe
/// message and stable status/code; everything else is a sanitized 500. The
/// response body is <c>{ error, code }</c> (additive to the Node-era
/// <c>{ error }</c> contract) so callers can branch on a stable machine code
/// while the request ID stays in <c>X-Request-Id</c>. Logs contain only the
/// machine-readable code/exception type and request ID - never exception
/// detail or request content (plan §6 security baseline).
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
            int statusCode;
            string code;
            string error;

            if (exception is Database.DomainException domain)
            {
                SafeLog(() => logger.LogWarning(
                    "Domain rejection {ErrorCode} RequestId={RequestId}",
                    domain.ErrorCode,
                    httpContext.TraceIdentifier));
                statusCode = domain.StatusCode;
                code = domain.ErrorCode;
                error = domain.Message;
            }
            else
            {
                SafeLog(() => logger.LogError(
                    "Unhandled request exception {ExceptionType} RequestId={RequestId}",
                    exception.GetType().Name,
                    httpContext.TraceIdentifier));

                statusCode = StatusCodes.Status500InternalServerError;
                if (exception is BadHttpRequestException badRequest &&
                    badRequest.StatusCode is >= 400 and <= 599)
                {
                    statusCode = badRequest.StatusCode;
                }
                else if (exception is Npgsql.PostgresException postgres &&
                         OrganizationConstraints.Contains(postgres.ConstraintName ?? ""))
                {
                    // Direct SQL writers (fixtures, imports) hitting the
                    // organization integrity constraints get the same stable
                    // domain error as service-level validation.
                    SafeLog(() => logger.LogWarning(
                        "Organization constraint rejection {ConstraintName} RequestId={RequestId}",
                        postgres.ConstraintName,
                        httpContext.TraceIdentifier));
                    statusCode = StatusCodes.Status400BadRequest;
                }

                (code, error) = statusCode switch
                {
                    StatusCodes.Status413PayloadTooLarge => ("request_too_large", "Request too large"),
                    StatusCodes.Status400BadRequest when exception is Npgsql.PostgresException =>
                        ("invalid_organization_relationship", "Invalid organization relationship"),
                    >= 400 and < 500 => ("invalid_request", "Invalid request"),
                    _ => ("internal_error", "Internal server error"),
                };
            }

            httpContext.Response.Clear();
            httpContext.Response.StatusCode = statusCode;
            httpContext.Response.Headers["X-Request-Id"] = httpContext.TraceIdentifier;
            await httpContext.Response.WriteAsJsonAsync(
                new { error, code }, httpContext.RequestAborted);
        }
    }

    /// <summary>Organization integrity constraints from
    /// 0027_organization_integrity (see docs/ASP.NET-BACKEND-ARCHITECTURE-AUDIT.md).
    /// </summary>
    private static readonly HashSet<string> OrganizationConstraints = new(StringComparer.Ordinal)
    {
        "User_departmentId_organizationId_fkey",
        "User_global_department_check",
        "User_manager_organization_check",
    };

    /// <summary>A failing logging provider must never replace the sanitized
    /// request outcome with a secondary exception.</summary>
    private static void SafeLog(Action write)
    {
        try
        {
            write();
        }
        catch
        {
            // Deliberately ignored: logging is best-effort here.
        }
    }
}
