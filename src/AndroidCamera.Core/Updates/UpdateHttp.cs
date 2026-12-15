namespace AndroidCamera.Core.Updates;

/// <summary>
/// One HTTP GET without following redirects (the updater checks every hop itself). Implemented over HttpClient
/// in the application and by fakes in the tests.
/// </summary>
public interface IUpdateHttp
{
    /// <param name="headers">Request headers to add (If-None-Match, Accept…).</param>
    /// <exception cref="HttpRequestException">No connection.</exception>
    Task<UpdateResponse> GetAsync(Uri url, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken);
}

/// <summary>A response: status, the headers the updater reads and the body stream (read only on success).</summary>
public sealed class UpdateResponse(int status, IReadOnlyDictionary<string, string> headers, Stream body, long? contentLength = null) : IDisposable
{
    public int Status { get; } = status;
    public Stream Body { get; } = body;
    public long? ContentLength { get; } = contentLength;

    public string? Header(string name) =>
        headers.TryGetValue(name, out var v) ? v : headers.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    public bool IsRedirect => Status is 301 or 302 or 303 or 307 or 308;

    public void Dispose() => Body.Dispose();
}
