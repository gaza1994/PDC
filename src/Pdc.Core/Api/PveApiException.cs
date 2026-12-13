using System.Net;

namespace Pdc.Core.Api;

public sealed class PveApiException(HttpStatusCode status, string message, string? body = null)
    : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = status;
    public string? Body { get; } = body;
}

/// <summary>Login needs a second factor; call <see cref="PveClient.CompleteTotpAsync"/>.</summary>
public sealed class TotpRequiredException() : Exception("Two-factor code required.");
