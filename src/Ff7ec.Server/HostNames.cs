using Microsoft.AspNetCore.Http;

namespace Ff7ec.Server;

public static class HostNames
{
    /// <summary>
    /// Lookup key for a Host header or captured host: lowercase, without a port, so that
    /// "API.example.com:443" and "api.example.com" find the same captures and saved state.
    /// </summary>
    public static string Normalize(string? host) =>
        string.IsNullOrEmpty(host) ? string.Empty : new HostString(host).Host.ToLowerInvariant();
}
