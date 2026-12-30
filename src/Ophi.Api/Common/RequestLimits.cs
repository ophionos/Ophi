using Microsoft.AspNetCore.Mvc;

namespace Ophi.Api.Common;

/// <summary>
/// How large a request body may be. Kestrel's default is 30 MB, and a rejected command is logged with its
/// text fields, so one anonymous login with a 27 MB "email" wrote 54 MB to the log.
/// </summary>
public static class RequestLimits
{
    /// <summary>For every endpoint that does not set its own limit (the imports do).</summary>
    public const long DefaultBodyBytes = 1024 * 1024;

    /// <summary>For the credential endpoints, some of which anyone can call.</summary>
    public const long AuthBodyBytes = 16 * 1024;

    /// <summary>What every endpoint that takes or checks a credential needs: the per-IP rate limit and a small body.</summary>
    public static RouteHandlerBuilder RequireAuthLimits(this RouteHandlerBuilder builder) =>
        builder.RequireRateLimiting("auth").WithMetadata(new RequestSizeLimitAttribute(AuthBodyBytes));
}
