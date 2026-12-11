namespace Backend.Configuration;

/// <summary>
/// Names of the environment/configuration settings the API reads. Every
/// consumer references these constants instead of retyping strings, so a
/// rename is a compile error rather than a silently-null setting. The
/// deployment surfaces (.env.example, Compose, dev scripts, docs) are validated
/// against this list (docs/SINGLE-SOURCE-OF-TRUTH-AUDIT.md F8-F9).
/// </summary>
public static class AppSettings
{
    public const string OidcAuthority = "OIDC_AUTHORITY";
    public const string OidcIssuer = "OIDC_ISSUER";
    public const string OidcAudience = "OIDC_AUDIENCE";
    public const string OidcAllowedClientIds = "OIDC_ALLOWED_CLIENT_IDS";
    public const string OidcRequiredScope = "OIDC_REQUIRED_SCOPE";
    public const string LocalAuthEnabled = "LOCAL_AUTH_ENABLED";

    public const string HisBaseUrl = "HIS_BASE_URL";
    public const string HisAllowedHosts = "HIS_ALLOWED_HOSTS";
    public const string HisToken = "HIS_TOKEN";
    public const string StaffApiEndpoint = "STAFF_API_ENDPOINT";
    public const string StaffApiAllowedHosts = "STAFF_API_ALLOWED_HOSTS";
    public const string AuthToken = "AUTH_TOKEN";
    public const string StaffProfileSyncEnabled = "STAFF_PROFILE_SYNC_ENABLED";
    public const string StaffBranchOrgMap = "STAFF_BRANCH_ORG_MAP";

    public const string SmtpHost = "SMTP_HOST";
    public const string SmtpPort = "SMTP_PORT";
    public const string SmtpFrom = "SMTP_FROM";
    public const string SmtpUsername = "SMTP_USERNAME";
    public const string SmtpPassword = "SMTP_PASSWORD";
    public const string SmtpSecure = "SMTP_SECURE";
    public const string EmailDeliveryEnabled = "EMAIL_DELIVERY_ENABLED";

    public const string DatabaseUrl = "DATABASE_URL";
    public const string DatabaseMigrationUrl = "DATABASE_MIGRATION_URL";
    public const string AzuriteConnectionString = "AZURITE_CONNECTION_STRING";
    public const string AzuriteContainer = "AZURITE_CONTAINER";

    public const string CorsOrigin = "CORS_ORIGIN";
    public const string RateLimitMax = "RATE_LIMIT_MAX";
    public const string RateLimitAuthMax = "RATE_LIMIT_AUTH_MAX";
    public const string RateLimitUploadMax = "RATE_LIMIT_UPLOAD_MAX";

    /// <summary>Request header carrying the delegated Graph token (not a setting).</summary>
    public const string GraphTokenHeader = "X-Microsoft-Graph-Token";
}
