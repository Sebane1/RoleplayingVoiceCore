namespace RoleplayingVoiceCore;

internal sealed class RelayTeeStream : Stream
{
    private readonly Stream _cache;
    private readonly Stream _playback;

    public RelayTeeStream(Stream cache, Stream playback)
    {
        _cache = cache;
        _playback = playback;
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Flush()
    {
        _cache.Flush();
        _playback.Flush();
    }

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        await _cache.FlushAsync(cancellationToken);
        await _playback.FlushAsync(cancellationToken);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        _cache.Write(buffer, offset, count);
        _playback.Write(buffer, offset, count);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await _cache.WriteAsync(buffer, cancellationToken);
        await _playback.WriteAsync(buffer, cancellationToken);
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { }
}
