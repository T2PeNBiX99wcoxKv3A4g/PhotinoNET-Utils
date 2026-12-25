using System.IO.Pipelines;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace PhotinoNetUtils.Hosting;

/// <summary>
///     Captures the response body of an in-process request. A whole-file send is kept as a path so
///     the native layer streams it directly, matching the old Kestrel file response without copying
///     the file into memory. Everything else is buffered in memory; partial file ranges still work
///     through the stream fallback.
/// </summary>
internal sealed class InProcessResponseBodyFeature : IHttpResponseBodyFeature
{
    private readonly MemoryStream _body;
    private readonly StreamResponseBodyFeature _inner;

    public InProcessResponseBodyFeature(MemoryStream body, bool suppressBody = false)
    {
        _body = body;
        _inner = new StreamResponseBodyFeature(suppressBody ? Stream.Null : body);
        SuppressBody = suppressBody;
    }

    public bool SuppressBody { get; }

    public string? FilePath { get; private set; }

    public Stream Stream => _inner.Stream;

    public PipeWriter Writer => _inner.Writer;

    public void DisableBuffering() => _inner.DisableBuffering();

    public Task StartAsync(CancellationToken cancellationToken = default) => _inner.StartAsync(cancellationToken);

    public Task CompleteAsync() => _inner.CompleteAsync();

    public async Task SendFileAsync(string path, long offset, long? count,
                                    CancellationToken cancellationToken = default)
    {
        if (SuppressBody)
            return;

        if (offset == 0 && _body.Length == 0)
        {
            var file = new FileInfo(path);

            if (file.Exists && (count is null || count == file.Length))
            {
                FilePath = path;
                return;
            }
        }

        await _inner.SendFileAsync(path, offset, count, cancellationToken);
    }
}
