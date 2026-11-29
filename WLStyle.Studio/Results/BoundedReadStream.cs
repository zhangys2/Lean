namespace QuantConnect.WLStyle.Studio.ResultImport;

/// <summary>
/// Read-only wrapper that counts every byte consumed by the JSON parser. The importer still does a
/// cheap length pre-check, but this wrapper is what actually enforces the ceiling: a file that
/// grows after the pre-check cannot make the parser read more than the configured budget.
/// </summary>
internal sealed class BoundedReadStream : Stream
{
    private readonly Stream _inner;
    private readonly long _limit;
    private readonly string _limitMessage;
    private long _read;

    internal BoundedReadStream(Stream inner, long limit, string limitMessage)
    {
        _inner = inner;
        _limit = limit;
        _limitMessage = limitMessage;
    }

    private void Count(int count)
    {
        if (count <= 0)
        {
            return;
        }
        _read += count;
        if (_read > _limit)
        {
            throw new ResultLimitException(_limitMessage);
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = _inner.Read(buffer, offset, count);
        Count(read);
        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        var read = _inner.Read(buffer);
        Count(read);
        return read;
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Count(read);
        return read;
    }

    public override IAsyncResult BeginRead(
        byte[] buffer, int offset, int count, AsyncCallback callback, object state) =>
        _inner.BeginRead(buffer, offset, count, callback, state);

    public override int EndRead(IAsyncResult asyncResult)
    {
        var read = _inner.EndRead(asyncResult);
        Count(read);
        return read;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }
        base.Dispose(disposing);
    }
}
