using System.Collections.Concurrent;
using System.Net;

namespace MoodleAiStudio.Services;

public sealed class MoodleUserSession : IDisposable
{
    public required string SessionId { get; init; }
    public required string BaseUrl { get; init; }
    public required string AuthMode { get; init; }
    public string DisplayName { get; set; } = "Student";
    public string? SessKey { get; set; }
    public DateTimeOffset LastActive { get; set; } = DateTimeOffset.UtcNow;
    public required CookieContainer Cookies { get; init; }
    public required HttpClient Http { get; init; }

    public void Dispose() => Http.Dispose();
}

public sealed class MoodleSessionStore
{
    private readonly ConcurrentDictionary<string, MoodleUserSession> _sessions = new();
    private static readonly TimeSpan SessionTtl = TimeSpan.FromHours(6);

    public MoodleUserSession CreateSession(string baseUrl, string authMode)
    {
        PruneExpired();
        var id = Guid.NewGuid().ToString("N");
        var cookies = new CookieContainer();
        var handler = new HttpClientHandler
        {
            CookieContainer = cookies,
            UseCookies = true,
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All
        };
        var http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(25)
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");

        var session = new MoodleUserSession
        {
            SessionId = id,
            BaseUrl = baseUrl.TrimEnd('/'),
            AuthMode = authMode,
            Cookies = cookies,
            Http = http
        };
        _sessions[id] = session;
        return session;
    }

    public MoodleUserSession? Get(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        if (!_sessions.TryGetValue(sessionId, out var session)) return null;

        if (DateTimeOffset.UtcNow - session.LastActive > SessionTtl)
        {
            Remove(sessionId);
            return null;
        }

        session.LastActive = DateTimeOffset.UtcNow;
        return session;
    }

    public void Remove(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        if (_sessions.TryRemove(sessionId, out var session))
        {
            session.Dispose();
        }
    }

    private void PruneExpired()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kvp in _sessions)
        {
            if (now - kvp.Value.LastActive > SessionTtl)
            {
                Remove(kvp.Key);
            }
        }
    }
}
