using Npgsql;

namespace Backend.Database;

/// <summary>
/// Operation-scoped connection/transaction helpers. The pooled
/// <see cref="NpgsqlDataSource"/> is a singleton; connections are opened and
/// disposed at operation scope, and explicit transactions are passed through
/// atomic workflows (mirrors the Node Prisma `$transaction` boundaries).
/// </summary>
public static class Db
{
    public static async Task<NpgsqlConnection> OpenAsync(
        NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return connection;
    }

    public static async Task<NpgsqlTransaction> BeginAsync(
        NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        return await connection.BeginTransactionAsync(cancellationToken);
    }

    /// <summary>Npgsql parameter shorthand for nullable bigint columns.</summary>
    public static object BigInt(long? value) => value.HasValue ? value.Value : DBNull.Value;

    public static object Text(string? value) => value ?? DBNull.Value;

    public static object Timestamp(DateTime? value) => value.HasValue ? value.Value : DBNull.Value;

    public static long GetInt64OrNull(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? 0L : reader.GetInt64(ordinal);

    public static long? GetNullableInt64(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

    public static string? GetNullableString(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    public static decimal? GetNullableDecimal(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetDecimal(ordinal);

    public static DateTime? GetNullableDateTime(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetDateTime(ordinal);

    public static int? GetNullableInt32(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
}

/// <summary>
/// Domain errors mapped by <c>ApiExceptionHandler</c>/controllers to stable
/// HTTP outcomes. Message text is client-safe by construction.
/// </summary>
public class DomainException : Exception
{
    public int StatusCode { get; }
    public string ErrorCode { get; }

    public DomainException(int statusCode, string errorCode, string? message = null)
        : base(message ?? errorCode)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
    }

    public static DomainException BadRequest(string code, string? message = null) => new(400, code, message);
    public static DomainException Unauthorized(string code = "unauthorized") => new(401, code);
    public static DomainException Forbidden(string code = "forbidden") => new(403, code);
    public static DomainException NotFound(string code = "not_found") => new(404, code);
    public static DomainException Conflict(string code = "conflict") => new(409, code);
    public static DomainException Gone(string code = "gone") => new(410, code);
    public static DomainException PayloadTooLarge(string code = "payload_too_large") => new(413, code);
    public static DomainException UnsupportedMedia(string code = "unsupported_media_type") => new(415, code);
    public static DomainException Unavailable(string code = "temporarily_unavailable") => new(503, code);
    public static DomainException UpstreamFailure(string code = "upstream_failure") => new(502, code);
}
