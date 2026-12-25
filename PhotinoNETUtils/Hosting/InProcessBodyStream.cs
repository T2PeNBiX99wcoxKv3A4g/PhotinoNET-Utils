namespace PhotinoNetUtils.Hosting;

/// <summary>
///     Buffers a response in memory until it grows past the spool threshold, then moves it to a
///     temporary file so a large data answer or range slice is streamed instead of held twice.
/// </summary>
internal sealed class InProcessBodyStream : Stream
{
    private const int SpillThreshold = 4 * 1024 * 1024;

    private Stream _target = new MemoryStream();
    private string? _path;

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => _target.Length;

    public override long Position
    {
        get => _target.Position;
        set => throw new NotSupportedException();
    }

    public override void Flush() => _target.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => _target.FlushAsync(cancellationToken);

    public override void Write(byte[] buffer, int offset, int count) =>
        Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        EnsureCapacity(buffer.Length);
        _target.Write(buffer);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        EnsureCapacity(buffer.Length);

        return _target is FileStream file
            ? file.WriteAsync(buffer, cancellationToken)
            : WriteMemory(buffer, cancellationToken);
    }

    private ValueTask WriteMemory(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        _target.Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    private void EnsureCapacity(int incoming)
    {
        if (_target is MemoryStream memory && memory.Length + incoming > SpillThreshold)
            Spill(memory);
    }

    private void Spill(MemoryStream memory)
    {
        var path = SchemeServer.CreateSpool();
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        memory.Position = 0;
        memory.CopyTo(file);
        memory.Dispose();

        _target = file;
        _path = path;
    }

    /// <summary>Takes the completed answer out of the stream; the caller now owns the result.</summary>
    public (MemoryStream? Body, string? FilePath) Detach()
    {
        if (_target is MemoryStream memory)
        {
            _target = new MemoryStream();
            memory.Position = 0;
            return (memory, null);
        }

        if (_target is FileStream file)
        {
            file.Flush();
            file.Dispose();

            var path = _path!;
            _target = Stream.Null;
            _path = null;
            return (null, path);
        }

        return (null, null);
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _target.Dispose();

            if (_path is { Length: > 0 } path)
                try
                {
                    File.Delete(path);
                }
                catch (IOException)
                {
                    // The sweeper removes a spool that was still open.
                }
        }

        base.Dispose(disposing);
    }
}
