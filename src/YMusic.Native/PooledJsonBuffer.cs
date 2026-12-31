using System.Buffers;
using System.Text;
using System.Text.Json;

namespace YMusic.Native;

// Serialize directly into the storage transaction's input. A single owner
// holds the bytes through publication and verification, including async I/O.
internal sealed class PooledJsonBuffer(int maximumBytes, int estimatedBytes) : IBufferWriter<byte>, IDisposable
{
    private byte[] _buffer = ArrayPool<byte>.Shared.Rent(Math.Min(maximumBytes, estimatedBytes + 4096));
    private byte[]? _tail;
    private int _length;
    internal ReadOnlyMemory<byte> Written => _buffer.AsMemory(0, _length);
    internal bool LimitExceeded { get; private set; }

    internal void Write<T>(T value, JsonSerializerOptions options)
    {
        _tail = null;
        _length = 0;
        LimitExceeded = false;
        using var writer = new Utf8JsonWriter(this, new JsonWriterOptions
        {
            Indented = options.WriteIndented, IndentCharacter = options.IndentCharacter, IndentSize = options.IndentSize,
            NewLine = options.NewLine, Encoder = options.Encoder, MaxDepth = options.MaxDepth
        });
        JsonSerializer.Serialize(writer, value, options);
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        _tail = null;
        sizeHint = Math.Max(1, sizeHint);
        var remaining = maximumBytes - _length;
        if (sizeHint > remaining)
        {
            // UTF-16 input can reserve worst-case UTF-8 space plus the
            // writer's normal 4 KiB growth even for pure ASCII. Keep this
            // rare reservation out of the pool. Advance checks actual bytes.
            if (remaining == 0 || sizeHint > Encoding.UTF8.GetMaxByteCount(remaining) + 4096) ThrowLimit();
            _tail = new byte[sizeHint];
            return _tail;
        }
        EnsureCapacity(_length + sizeHint);
        return _buffer.AsMemory(_length);
    }

    public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

    public void Advance(int count)
    {
        if ((uint)count > (uint)(_tail?.Length ?? (_buffer.Length - _length))) throw new ArgumentOutOfRangeException(nameof(count));
        if (count > maximumBytes - _length) ThrowLimit();
        if (_tail is not null)
        {
            EnsureCapacity(_length + count);
            _tail.AsSpan(0, count).CopyTo(_buffer.AsSpan(_length));
            _tail = null;
        }
        _length += count;
    }

    private void EnsureCapacity(int required)
    {
        if (required <= _buffer.Length) return;
        var next = ArrayPool<byte>.Shared.Rent(required);
        Written.Span.CopyTo(next);
        ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);
        _buffer = next;
    }

    private void ThrowLimit()
    {
        LimitExceeded = true;
        throw new JsonException("Превышен допустимый размер сохраняемых данных.");
    }

    public void Dispose()
    {
        _tail = null;
        if (_buffer.Length == 0) return;
        ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);
        _buffer = [];
        _length = 0;
    }
}
