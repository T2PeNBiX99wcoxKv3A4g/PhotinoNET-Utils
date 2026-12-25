using System.Text;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Photino.NET;

namespace PhotinoNetUtils.Hosting;

/// <summary>
///     Runs a WebApplication's request pipeline without binding a socket or port. The scheme
///     handler hands requests straight to the captured <see cref="IHttpApplication{TContext}" /> and
///     returns its answer to the web view.
/// </summary>
internal sealed class InProcessServer : IServer
{
    private Func<IFeatureCollection, Task>? _process;

    public IFeatureCollection Features { get; } = new FeatureCollection();

    public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken)
        where TContext : notnull
    {
        _process = async features =>
        {
            var context = application.CreateContext(features);
            Exception? error = null;

            try
            {
                await application.ProcessRequestAsync(context);
            }
            catch (Exception ex)
            {
                error = ex;
                throw;
            }
            finally
            {
                application.DisposeContext(context, error);
            }
        };

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _process = null;
        return Task.CompletedTask;
    }

    public void Dispose() => _process = null;

    /// <summary>Executes one data request through the app's real ASP.NET pipeline.</summary>
    public async Task<PhotinoResourceResponse> SendAsync(IServiceProvider services, string method, string path,
                                                          string query, string? requestHeaders, byte[] body)
    {
        var process = _process ?? throw new InvalidOperationException("The in-process server is not started.");
        var headers = ReadRequestHeaders(requestHeaders);
        headers["Host"] = "localhost";

        if (body.Length > 0 ||
            method.Equals("POST", StringComparison.OrdinalIgnoreCase) ||
            method.Equals("PUT", StringComparison.OrdinalIgnoreCase) ||
            method.Equals("PATCH", StringComparison.OrdinalIgnoreCase))
            headers.ContentLength = body.Length;

        var request = new HttpRequestFeature
        {
            Method = method,
            Scheme = "http",
            PathBase = "",
            Path = path,
            QueryString = query,
            RawTarget = path + query,
            Protocol = "HTTP/1.1",
            Headers = headers,
            Body = new MemoryStream(body, writable: false)
        };
        var response = new HttpResponseFeature();
        var suppressBody = string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);
        var responseBodyFeature = new InProcessResponseBodyFeature(suppressBody);
        var features = new FeatureCollection();
        features.Set<IHttpRequestFeature>(request);
        features.Set<IHttpResponseFeature>(response);
        features.Set<IHttpResponseBodyFeature>(responseBodyFeature);

        try
        {
            var context = new DefaultHttpContext(features)
            {
                RequestServices = services
            };

            await process(features);
        }
        catch
        {
            responseBodyFeature.Abort();
            throw;
        }

        var responseHeaders = new StringBuilder();

        foreach (var header in response.Headers)
        foreach (var value in header.Value)
            responseHeaders.Append(header.Key).Append(": ").Append(value).Append("\r\n");

        var noBody = suppressBody || response.StatusCode is StatusCodes.Status204NoContent
            or StatusCodes.Status304NotModified;

        if (noBody)
        {
            responseBodyFeature.Abort();

            return new PhotinoResourceResponse
            {
                StatusCode = response.StatusCode,
                Headers = responseHeaders.ToString()
            };
        }

        var (responseBody, file, length) = responseBodyFeature.Detach();

        if (!response.Headers.ContainsKey("Content-Length"))
            responseHeaders.Append("Content-Length: ").Append(length).Append("\r\n");

        if (file is { Length: > 0 })
            return new PhotinoResourceResponse
            {
                StatusCode = response.StatusCode,
                Headers = responseHeaders.ToString(),
                FilePath = file
            };

        return new PhotinoResourceResponse
        {
            StatusCode = response.StatusCode,
            Headers = responseHeaders.ToString(),
            Body = responseBody
        };
    }

    private static HeaderDictionary ReadRequestHeaders(string? requestHeaders)
    {
        var headers = new HeaderDictionary();

        // The Windows native side may join headers with literal \r\n characters instead of real
        // line breaks; normalize both spellings before parsing.
        var normalized = (requestHeaders ?? "").Replace("\\r\\n", "\r\n", StringComparison.Ordinal);

        foreach (var line in normalized.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');

            if (colon <= 0)
                continue;

            var name = line[..colon].Trim();

            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Connection", StringComparison.OrdinalIgnoreCase))
                continue;

            var value = line[(colon + 1)..].Trim();

            headers[name] = headers.TryGetValue(name, out var existing) && existing.Count > 0
                ? $"{existing}, {value}"
                : value;
        }

        return headers;
    }
}
