using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Extensions;

namespace Ff7ec.Server;

/// <summary>
/// Records requests the ReplayStore had no captured response for, so they can be
/// reviewed later and filled in by capturing more real traffic (or hand-authored).
/// </summary>
public sealed class GapLogger
{
    private readonly string _gapsRoot;
    private readonly ILogger<GapLogger> _logger;
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly object _seenLock = new();

    public GapLogger(ILogger<GapLogger> logger, string gapsRoot)
    {
        _logger = logger;
        _gapsRoot = gapsRoot;
        Directory.CreateDirectory(_gapsRoot);
    }

    public async Task LogAsync(HttpRequest request, byte[] body)
    {
        // A request the client repeats (polling, retries) adds nothing new: keep one
        // gap file per distinct host, method, path+query and body per server run.
        var key = string.Join('\n',
            request.Headers.Host.ToString(),
            request.Method,
            request.GetEncodedPathAndQuery(),
            Convert.ToHexString(SHA256.HashData(body)));
        lock (_seenLock)
        {
            if (!_seen.Add(key))
            {
                _logger.LogDebug(
                    "GAP repeated (already logged this run): {Method} {Host}{Path}",
                    request.Method, request.Headers.Host, request.GetEncodedPathAndQuery());
                return;
            }
        }

        var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd'T'HHmmss'.'fffZ");
        var slug = string.Join("_", request.Path.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries)).Trim('_');
        if (slug.Length == 0) slug = "root";
        if (slug.Length > 60) slug = slug[..60];
        // The random suffix keeps two distinct requests in the same millisecond apart.
        var baseName = $"{timestamp}_{request.Method}_{slug}_{Guid.NewGuid().ToString("N")[..8]}";

        var record = new
        {
            host = request.Headers.Host.ToString(),
            method = request.Method,
            pathAndQuery = request.GetEncodedPathAndQuery(),
            headers = request.Headers.Select(h => new[] { h.Key, h.Value.ToString() }).ToList(),
        };

        var metaPath = Path.Combine(_gapsRoot, baseName + ".request.json");
        var bodyPath = Path.Combine(_gapsRoot, baseName + ".body.bin");

        await File.WriteAllTextAsync(metaPath, JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true }));
        if (body.Length > 0)
            await File.WriteAllBytesAsync(bodyPath, body);

        _logger.LogWarning(
            "GAP (no captured response): {Method} {Host}{Path} -> logged to {File}",
            request.Method, request.Headers.Host, request.GetEncodedPathAndQuery(), metaPath);
    }
}
