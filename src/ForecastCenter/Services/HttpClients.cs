using System.Net;

namespace ForecastCenter.Services;

/// <summary>Creates HTTP clients with compression, HTTP/2 multiplexing, and connection pooling.</summary>
internal static class HttpClients
{
    private static readonly SocketsHttpHandler SharedHandler = new()
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        EnableMultipleHttp2Connections = true
    };

    public static HttpClient Create(string userAgent, TimeSpan timeout)
    {
        var client = new HttpClient(SharedHandler, disposeHandler: false)
        {
            Timeout = timeout,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        return client;
    }
}
