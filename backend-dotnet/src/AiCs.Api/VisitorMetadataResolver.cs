using AiCs.Application.Conversations;

namespace AiCs.Api;

internal static class VisitorMetadataResolver
{
    public static VisitorMetadata Resolve(HttpRequest request, string? website, string? referrer,
        string? browser, string? os, string? language)
    {
        if (string.IsNullOrEmpty(browser) || string.IsNullOrEmpty(os))
        {
            var ua = request.Headers.UserAgent.ToString().ToLowerInvariant();
            if (string.IsNullOrEmpty(browser))
            {
                browser = ua switch
                {
                    var s when s.Contains("edg/") => "Edge",
                    var s when s.Contains("chrome/") => "Chrome",
                    var s when s.Contains("firefox/") => "Firefox",
                    var s when s.Contains("safari/") => "Safari",
                    _ => "Unknown"
                };
            }

            if (string.IsNullOrEmpty(os))
            {
                os = ua switch
                {
                    var s when s.Contains("windows nt") => "Windows",
                    var s when s.Contains("mac os x") || s.Contains("macintosh") => "macOS",
                    var s when s.Contains("android") => "Android",
                    var s when s.Contains("iphone") || s.Contains("ipad") => "iOS",
                    var s when s.Contains("linux") => "Linux",
                    _ => "Unknown"
                };
            }
        }

        var ip = request.Headers["X-Forwarded-For"].FirstOrDefault()?
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (string.IsNullOrEmpty(ip)) ip = request.Headers["X-Real-IP"].FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(ip)) ip = request.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "";
        return new VisitorMetadata(website, referrer, browser, os, language, ip[..Math.Min(ip.Length, 255)]);
    }
}
