using System.Net.Sockets;
using System.Text;

namespace SunSyncRGB.Shared.Ipc;

public enum BoundedLineStatus
{
    /// <summary>A complete line was read (terminated by '\n', or the final unterminated line before EOF).</summary>
    Line,

    /// <summary>The stream ended and no further data is pending.</summary>
    EndOfStream,

    /// <summary>The pending line exceeded the configured byte limit; the reader must not be used any further.</summary>
    TooLong
}

public readonly record struct BoundedLineResult(BoundedLineStatus Status, string? Line)
{
    public static BoundedLineResult EndOfStream { get; } = new(BoundedLineStatus.EndOfStream, null);
    public static BoundedLineResult TooLong { get; } = new(BoundedLineStatus.TooLong, null);
}

/// <summary>
/// Reads '\n'-delimited UTF-8 lines from a stream while enforcing a hard per-line byte limit.
/// Unlike <see cref="StreamReader.ReadLineAsync()"/>, memory usage is bounded by <c>maxLineBytes + 1</c>
/// regardless of what the peer sends, so an oversized line is detected without unbounded buffering.
/// </summary>
public sealed class BoundedLineReader
{
    private const int InitialBufferSize = 4096;
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private readonly Stream _stream;
    private readonly int _maxLineBytes;
    private readonly int _maxBufferSize;
    private byte[] _buffer;
    private int _start;
    private int _end;
    private bool _bomChecked;
    private bool _eof;
    private bool _faulted;

    public BoundedLineReader(Stream stream, int maxLineBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLineBytes, 1);

        _stream = stream;
        _maxLineBytes = maxLineBytes;
        _maxBufferSize = checked(maxLineBytes + 1); // line content + '\n'
        _buffer = new byte[Math.Min(InitialBufferSize, _maxBufferSize)];
    }

    public int MaxLineBytes => _maxLineBytes;

    public async ValueTask<BoundedLineResult> ReadLineAsync(CancellationToken cancellationToken = default)
    {
        if (_faulted)
        {
            return BoundedLineResult.TooLong;
        }

        while (true)
        {
            var pending = _end - _start;
            if (pending > 0)
            {
                var newlineIndex = Array.IndexOf(_buffer, (byte)'\n', _start, pending);
                if (newlineIndex >= 0)
                {
                    var lineLength = newlineIndex - _start;
                    if (lineLength > _maxLineBytes)
                    {
                        _faulted = true;
                        return BoundedLineResult.TooLong;
                    }

                    var line = DecodeLine(_start, lineLength);
                    _start = newlineIndex + 1;
                    return new BoundedLineResult(BoundedLineStatus.Line, line);
                }

                if (pending > _maxLineBytes)
                {
                    // No terminator within the allowed window: reject without buffering any further.
                    _faulted = true;
                    return BoundedLineResult.TooLong;
                }
            }

            if (_eof)
            {
                if (pending == 0)
                {
                    return BoundedLineResult.EndOfStream;
                }

                var finalLine = DecodeLine(_start, pending);
                _start = _end;
                return new BoundedLineResult(BoundedLineStatus.Line, finalLine);
            }

            EnsureFreeSpace();

            int read;
            try
            {
                read = await _stream.ReadAsync(_buffer.AsMemory(_end, _buffer.Length - _end), cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex) when (
                ex.InnerException is SocketException socketException &&
                socketException.SocketErrorCode == SocketError.ConnectionReset)
            {
                // A reset ends the connection, but must not turn a partial frame into a request.
                _start = _end;
                _eof = true;
                continue;
            }

            if (read == 0)
            {
                _eof = true;
                continue;
            }

            _end += read;
            StripUtf8BomOnce();
        }
    }

    private void EnsureFreeSpace()
    {
        if (_end < _buffer.Length)
        {
            return;
        }

        // Compact consumed bytes first.
        if (_start > 0)
        {
            var pending = _end - _start;
            Buffer.BlockCopy(_buffer, _start, _buffer, 0, pending);
            _start = 0;
            _end = pending;
            if (_end < _buffer.Length)
            {
                return;
            }
        }

        // Grow geometrically, but never beyond maxLineBytes + 1.
        var newSize = (int)Math.Min((long)_buffer.Length * 2, _maxBufferSize);
        if (newSize <= _buffer.Length)
        {
            // Cannot happen: a full buffer of _maxBufferSize bytes without '\n' is reported as TooLong above.
            throw new InvalidOperationException("BoundedLineReader buffer invariant violated.");
        }

        Array.Resize(ref _buffer, newSize);
    }

    private void StripUtf8BomOnce()
    {
        if (_bomChecked)
        {
            return;
        }

        // Only the very beginning of the stream may carry a BOM (nothing consumed or compacted yet).
        if (_start != 0)
        {
            _bomChecked = true;
            return;
        }

        ReadOnlySpan<byte> bom = [0xEF, 0xBB, 0xBF];
        var available = Math.Min(_end, 3);
        if (!_buffer.AsSpan(0, available).SequenceEqual(bom[..available]))
        {
            _bomChecked = true;
            return;
        }

        if (available == 3)
        {
            _bomChecked = true;
            _start = 3;
        }
    }

    private string DecodeLine(int offset, int length)
    {
        if (length > 0 && _buffer[offset + length - 1] == (byte)'\r')
        {
            length--;
        }

        return length == 0 ? string.Empty : Utf8.GetString(_buffer, offset, length);
    }
}
