using System.Net;
using XBsync.Models;

namespace XBsync.Services;

// The production storage service is linked unchanged. No authentication or network is used.
internal sealed class XboxSession
{
    internal string Token => "test";
    internal string UserHash => "test";
    internal XboxProfile Profile { get; } = new("123", "Local test");
    internal DateTimeOffset ExpiresAt => DateTimeOffset.UtcNow.AddHours(1);
}
public sealed class XboxAuthenticationService
{
    internal XboxSession CurrentSession { get; } = new();
}
public sealed class XboxServiceException(string message, bool isPermissionDenied = false, HttpStatusCode? statusCode = null) : Exception(message)
{
    public bool IsPermissionDenied { get; } = isPermissionDenied;
    public HttpStatusCode? StatusCode { get; } = statusCode;
}
