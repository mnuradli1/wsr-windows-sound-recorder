using System.Net;

namespace WSR.Services.AI;

public sealed class LocalOnlyPrivacyException(Uri blockedUri)
    : InvalidOperationException(
        $"Blocked outbound request to '{blockedUri.Host}' because Local-Only / Air-Gap Mode is enabled. Only loopback (localhost/127.0.0.1) endpoints are permitted.")
{
    public Uri BlockedUri { get; } = blockedUri;
}

/// <summary>
/// Hard network-layer privacy boundary. When Local-Only / Air-Gap Mode is enabled,
/// every non-loopback HTTP request is rejected before any socket is opened.
/// </summary>
public sealed class LocalOnlyHttpMessageHandler : DelegatingHandler
{
    private readonly Func<bool> isLocalOnlyModeEnabled;

    public LocalOnlyHttpMessageHandler(
        Func<bool> isLocalOnlyModeEnabled,
        HttpMessageHandler? innerHandler = null)
        : base(innerHandler ?? new SocketsHttpHandler())
    {
        this.isLocalOnlyModeEnabled = isLocalOnlyModeEnabled ?? throw new ArgumentNullException(nameof(isLocalOnlyModeEnabled));
    }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (isLocalOnlyModeEnabled() && request.RequestUri is { } uri && !IsLoopbackUri(uri))
        {
            throw new LocalOnlyPrivacyException(uri);
        }

        return base.SendAsync(request, cancellationToken);
    }

    public static bool IsLoopbackUri(Uri uri)
    {
        if (uri.IsLoopback)
        {
            return true;
        }

        var host = uri.Host;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip);
    }
}
