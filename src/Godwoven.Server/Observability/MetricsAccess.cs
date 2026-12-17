using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Godwoven.Server.Observability;

/// <summary>
/// Who may read <c>GET /metrics</c>. With <c>Server:MetricsToken</c> set, the caller must send
/// <c>Authorization: Bearer &lt;token&gt;</c>. Without it, only a loopback caller is served, which
/// covers a scraper on the same host and the container's own health checks.
/// </summary>
public static class MetricsAccess
{
    /// <summary>Returns null when the caller may read metrics, or the response to send instead.</summary>
    public static IResult? Check(HttpContext context, string? configuredToken)
    {
        if (!string.IsNullOrEmpty(configuredToken))
        {
            var header = context.Request.Headers.Authorization.ToString();
            const string prefix = "Bearer ";
            var presented = header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? header[prefix.Length..].Trim() : "";
            if (presented.Length > 0 && FixedTimeEquals(presented, configuredToken)) return null;
            context.Response.Headers.WWWAuthenticate = "Bearer";
            return Results.StatusCode(StatusCodes.Status401Unauthorized);
        }
        return IsLoopback(context.Connection.RemoteIpAddress)
            ? null
            : Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    static bool IsLoopback(IPAddress? address) =>
        address != null && IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    static bool FixedTimeEquals(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));
}
