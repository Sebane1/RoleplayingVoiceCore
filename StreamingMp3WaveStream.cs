using System.Collections.Concurrent;
using NAudio.Wave;

namespace RoleplayingVoiceCore;

/// <summary>
/// A non-seekable MP3 input pipe and incremental decoder for audio received in chunks.
/// The writer receives network chunks while the WaveStream decodes and plays frames.
/// </summary>
public sealed class StreamingMp3Input
{
    private readonly BlockingCollection<byte[]> _chunks = new(new ConcurrentQueue<byte[]>());
    private int _completed;
    private byte[]? _currentChunk;
    private int _currentOffset;
    private readonly object _readLock = new();

    public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (data.IsEmpty || Volatile.Read(ref _completed) != 0)
            return Task.CompletedTask;

        cancellationToken.ThrowIfCancellationRequested();
        byte[] copy = data.ToArray();
        try
        {
            _chunks.Add(copy);
        }
        catch (InvalidOperationException)
        {
            // Playback may finish or be cancelled while the HTTP response is closing.
        }
        return Task.CompletedTask;
    }

    public void Complete()
    {
        if (Interlocked.Exchange(ref _completed, 1) == 0)
            _chunks.CompleteAdding();
    }

    internal int Read(byte[] buffer, int offset, int count)
    {
        if (count == 0)
            return 0;

        lock (_readLock)
        {
            if (_currentChunk == null || _currentOffset >= _currentChunk.Length)
            {
                try
                {
                    _currentChunk = _chunks.Take();
                    _currentOffset = 0;
                }
                catch (InvalidOperationException)
                {
                    return 0;
                }
            }

            int copied = Math.Min(count, _currentChunk.Length - _currentOffset);
            Buffer.BlockCopy(_currentChunk, _currentOffset, buffer, offset, copied);
            _currentOffset += copied;
            return copied;
        }
    }
}

/// <summary>Decodes MP3 frames on demand from a stream that is still being written.</summary>
public sealed class StreamingMp3WaveStream : WaveStream
{
    private readonly StreamingMp3Input _input;
    private readonly byte[] _mp3ReadBuffer = new byte[8192];
    private IMp3FrameDecompressor? _decompressor;
    private WaveFormat? _waveFormat;
    private byte[] _decodedBuffer = new byte[32768];
    private int _decodedCount;
    private int _decodedOffset;
    private long _position;
    private bool _disposed;

    public StreamingMp3WaveStream(StreamingMp3Input input)
    {
        _input = input;
        if (!LoadNextFrame())
            throw new InvalidDataException("The response did not contain a decodable MP3 frame.");
    }

    public override WaveFormat WaveFormat => _waveFormat ?? throw new InvalidOperationException("MP3 stream has not been initialized.");
    public override long Length => long.MaxValue;
    public override long Position
    {
        get => _position;
        set
        {
            if (value != 0 || _position != 0)
                throw new NotSupportedException("A live MP3 stream cannot be repositioned.");
        }
    }

    public override bool CanSeek => false;

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_disposed)
            return 0;

        int copied = 0;
        while (copied < count)
        {
            if (_decodedOffset >= _decodedCount)
            {
                if (!LoadNextFrame())
                    break;
            }

            int available = _decodedCount - _decodedOffset;
            int toCopy = Math.Min(count - copied, available);
            Buffer.BlockCopy(_decodedBuffer, _decodedOffset, buffer, offset + copied, toCopy);
            _decodedOffset += toCopy;
            copied += toCopy;
            _position += toCopy;
        }
        return copied;
    }

    private bool LoadNextFrame()
    {
        while (true)
        {
            Mp3Frame? frame = Mp3Frame.LoadFromStream(new InputStreamAdapter(_input));
            if (frame == null)
                return false;

            if (_decompressor == null)
            {
                int channels = frame.ChannelMode == ChannelMode.Mono ? 1 : 2;
                _decompressor = new AcmMp3FrameDecompressor(
                    new Mp3WaveFormat(frame.SampleRate, channels, frame.FrameLength, frame.BitRate));
                _waveFormat = _decompressor.OutputFormat;
            }

            _decodedCount = _decompressor.DecompressFrame(frame, _decodedBuffer, 0);
            _decodedOffset = 0;
            if (_decodedCount > 0)
                return true;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _decompressor?.Dispose();
            _input.Complete();
        }
        base.Dispose(disposing);
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException("A live MP3 stream cannot be repositioned.");

    private sealed class InputStreamAdapter : Stream
    {
        private readonly StreamingMp3Input _input;
        public InputStreamAdapter(StreamingMp3Input input) => _input = input;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _input.Read(buffer, offset, count);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
