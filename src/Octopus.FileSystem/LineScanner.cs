using System.Buffers;

namespace Octopus.FileSystem;

/// <summary>What a <see cref="LineScanner"/> callback wants next.</summary>
internal enum LineAction
{
    /// <summary>The line is consumed; go on.</summary>
    Continue,
    /// <summary>The line is consumed; stop after it.</summary>
    Stop,
    /// <summary>Stop and leave this line for the next call (it is not consumed).</summary>
    StopBefore,
}

/// <param name="line">The line without its terminator (<c>\n</c>, and a <c>\r</c> before it); the UTF-8 byte order mark of the first line of a file is removed.</param>
/// <param name="terminated">False for a last line that has no line break (yet).</param>
internal delegate LineAction LineCallback(ReadOnlySpan<byte> line, bool terminated);

/// <param name="NextOffset">The start of the first line that was not consumed.</param>
/// <param name="ReachedEnd">The whole file was looked at (what is left after <paramref name="NextOffset"/> is at most an unconsumed last line).</param>
/// <param name="Overlong">Terminated lines over the length limit, passed over without being buffered.</param>
internal readonly record struct LineScanResult(long NextOffset, bool ReachedEnd, int Overlong);

/// <summary>
/// Splits a file into lines from a byte offset without ever holding more than one line (up to the length limit) and
/// a 64 KB read buffer. Offsets stay exact, so every <see cref="LineScanResult.NextOffset"/> is a line start that a
/// later call can resume from. Lines are bytes; decoding is the caller's.
/// </summary>
internal static class LineScanner
{
    private const int ChunkSize = 64 * 1024;

    /// <param name="required">
    /// Byte strings a wanted line contains. A terminated line missing any of them is passed over without the callback
    /// and, when it spans chunks, without being buffered: only a vectorized search runs over it. A line that has them
    /// all and spans chunks is read again from the file when it ends. An unterminated last line always reaches the
    /// callback (it may be half written). Lines over the limit are counted only when they have them all.
    /// </param>
    public static LineScanResult Scan(Stream stream, long fromOffset, int maxLineLength, LineCallback callback, CancellationToken token,
        IReadOnlyList<byte[]>? required = null)
    {
        if (required is { Count: > 0 }) return ScanFiltered(stream, fromOffset, maxLineLength, callback, token, new RequiredText(required));
        stream.Seek(fromOffset, SeekOrigin.Begin);
        var chunk = ArrayPool<byte>.Shared.Rent(ChunkSize);
        var pending = new PendingLine();
        try
        {
            var chunkOffset = fromOffset;   // file offset of chunk[0]
            var lineStart = fromOffset;
            var overlong = 0;
            var skipping = false;           // inside a line that is already over the limit
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var read = stream.Read(chunk, 0, ChunkSize);
                if (read == 0) break;
                var index = 0;
                while (index < read)
                {
                    var rest = chunk.AsSpan(index, read - index);
                    var newline = rest.IndexOf((byte)'\n');
                    if (newline < 0)
                    {
                        if (!skipping && !pending.TryAppend(rest, maxLineLength)) skipping = true;
                        break;
                    }
                    var lineEnd = chunkOffset + index + newline + 1;
                    if (skipping)
                    {
                        overlong++;
                        skipping = false;
                        pending.Clear();
                    }
                    else
                    {
                        ReadOnlySpan<byte> line = default;
                        bool fits;
                        if (pending.Length == 0)
                        {
                            line = rest[..newline]; // the whole line is in this chunk: no copy
                            fits = line.Length <= maxLineLength;
                        }
                        else
                        {
                            fits = pending.TryAppend(rest[..newline], maxLineLength);
                            if (fits) line = pending.Span;
                        }
                        if (!fits)
                        {
                            overlong++;
                        }
                        else
                        {
                            var action = callback(Trim(line, lineStart), terminated: true);
                            if (action == LineAction.StopBefore) return new LineScanResult(lineStart, false, overlong);
                            if (action == LineAction.Stop) return new LineScanResult(lineEnd, false, overlong);
                        }
                        pending.Clear();
                    }
                    lineStart = lineEnd;
                    index += newline + 1;
                }
                chunkOffset += read;
            }

            // End of file. A line still over the limit, or one without a line break, may be half written.
            if (!skipping && pending.Length > 0)
            {
                var action = callback(Trim(pending.Span, lineStart), terminated: false);
                if (action != LineAction.StopBefore) return new LineScanResult(chunkOffset, true, overlong);
            }
            return new LineScanResult(lineStart, true, overlong);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
            pending.Dispose();
        }
    }

    private static LineScanResult ScanFiltered(Stream stream, long fromOffset, int maxLineLength, LineCallback callback, CancellationToken token,
        RequiredText filter)
    {
        stream.Seek(fromOffset, SeekOrigin.Begin);
        var chunk = ArrayPool<byte>.Shared.Rent(ChunkSize);
        byte[]? reread = null;
        try
        {
            var chunkOffset = fromOffset;   // file offset of chunk[0]
            var lineStart = fromOffset;
            var overlong = 0;
            long carried = 0;               // bytes of the current line in earlier chunks (looked at, not kept)
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var read = stream.Read(chunk, 0, ChunkSize);
                if (read == 0) break;
                var chunkEnd = chunkOffset + read;
                var index = 0;
                while (index < read)
                {
                    var rest = chunk.AsSpan(index, read - index);
                    var newline = rest.IndexOf((byte)'\n');
                    if (newline < 0)
                    {
                        filter.Feed(rest);
                        carried += rest.Length;
                        break;
                    }
                    var lineEnd = chunkOffset + index + newline + 1;
                    var segment = rest[..newline];
                    bool wanted;
                    if (carried == 0)
                    {
                        wanted = filter.ContainsAll(segment);
                    }
                    else
                    {
                        filter.Feed(segment);
                        wanted = filter.AllSeen;
                    }
                    if (wanted)
                    {
                        var length = carried + segment.Length;
                        if (length > maxLineLength)
                        {
                            overlong++;
                        }
                        else
                        {
                            var line = carried == 0 ? segment : ReadAgain(stream, lineStart, (int)length, ref reread, chunkEnd);
                            var action = callback(Trim(line, lineStart), terminated: true);
                            if (action == LineAction.StopBefore) return new LineScanResult(lineStart, false, overlong);
                            if (action == LineAction.Stop) return new LineScanResult(lineEnd, false, overlong);
                        }
                    }
                    carried = 0;
                    filter.Reset();
                    lineStart = lineEnd;
                    index += newline + 1;
                }
                chunkOffset = chunkEnd;
            }

            // End of file: a line without a line break may be half written, so the caller decides whatever it holds.
            if (carried > 0 && carried <= maxLineLength)
            {
                var line = ReadAgain(stream, lineStart, (int)carried, ref reread, chunkOffset);
                var action = callback(Trim(line, lineStart), terminated: false);
                if (action != LineAction.StopBefore) return new LineScanResult(chunkOffset, true, overlong);
            }
            return new LineScanResult(lineStart, true, overlong);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
            if (reread is not null) ArrayPool<byte>.Shared.Return(reread);
        }
    }

    /// <summary>Reads <paramref name="length"/> bytes at <paramref name="offset"/>, then puts the stream back at <paramref name="resumeAt"/>.</summary>
    private static ReadOnlySpan<byte> ReadAgain(Stream stream, long offset, int length, ref byte[]? buffer, long resumeAt)
    {
        if (buffer is null || buffer.Length < length)
        {
            if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
            buffer = ArrayPool<byte>.Shared.Rent(Math.Max(length, ChunkSize));
        }
        stream.Seek(offset, SeekOrigin.Begin);
        stream.ReadExactly(buffer, 0, length);
        stream.Seek(resumeAt, SeekOrigin.Begin);
        return buffer.AsSpan(0, length);
    }

    private static ReadOnlySpan<byte> Trim(ReadOnlySpan<byte> line, long lineStart)
    {
        if (lineStart == 0 && line.StartsWith(TextCodec.Utf8Preamble)) line = line[3..];
        if (line.Length > 0 && line[^1] == (byte)'\r') line = line[..^1];
        return line;
    }

    /// <summary>Which required byte strings a line fed in parts has shown so far, including ones split between parts.</summary>
    private sealed class RequiredText
    {
        private readonly byte[][] _needles;
        private readonly bool[] _seen;
        private readonly byte[] _tail;      // the last (longest needle - 1) bytes fed, for needles split between parts
        private int _tailLength;
        private int _missing;

        public RequiredText(IReadOnlyList<byte[]> needles)
        {
            _needles = [.. needles];
            _seen = new bool[_needles.Length];
            _tail = new byte[Math.Max(0, _needles.Max(n => n.Length) - 1)];
            Reset();
        }

        public bool AllSeen => _missing == 0;

        public void Reset()
        {
            Array.Clear(_seen);
            _missing = _needles.Length;
            _tailLength = 0;
        }

        public bool ContainsAll(ReadOnlySpan<byte> line)
        {
            foreach (var needle in _needles)
            {
                if (line.IndexOf(needle) < 0) return false;
            }
            return true;
        }

        public void Feed(ReadOnlySpan<byte> part)
        {
            if (_missing > 0)
            {
                if (_tailLength > 0)
                {
                    var head = Math.Min(part.Length, _tail.Length);
                    Span<byte> seam = stackalloc byte[_tailLength + head];
                    _tail.AsSpan(0, _tailLength).CopyTo(seam);
                    part[..head].CopyTo(seam[_tailLength..]);
                    Mark(seam);
                }
                Mark(part);
            }
            if (_tail.Length == 0) return;
            if (part.Length >= _tail.Length)
            {
                part[^_tail.Length..].CopyTo(_tail);
                _tailLength = _tail.Length;
            }
            else
            {
                var keep = Math.Min(_tailLength, _tail.Length - part.Length);
                _tail.AsSpan(_tailLength - keep, keep).CopyTo(_tail);
                part.CopyTo(_tail.AsSpan(keep));
                _tailLength = keep + part.Length;
            }
        }

        private void Mark(ReadOnlySpan<byte> span)
        {
            for (var i = 0; i < _needles.Length; i++)
            {
                if (!_seen[i] && span.IndexOf(_needles[i]) >= 0)
                {
                    _seen[i] = true;
                    _missing--;
                }
            }
        }
    }

    /// <summary>The part of a line that started in an earlier chunk. Pooled, grown on demand, never past the limit.</summary>
    private struct PendingLine : IDisposable
    {
        private byte[]? _buffer;

        public int Length { get; private set; }

        public readonly ReadOnlySpan<byte> Span => _buffer.AsSpan(0, Length);

        /// <summary>False (and nothing kept) when the line would exceed <paramref name="max"/>.</summary>
        public bool TryAppend(ReadOnlySpan<byte> bytes, int max)
        {
            if ((long)Length + bytes.Length > max)
            {
                Clear();
                return false;
            }
            if (_buffer is null || _buffer.Length < Length + bytes.Length)
            {
                var larger = ArrayPool<byte>.Shared.Rent(Math.Max(Length + bytes.Length, Math.Min(max, Math.Max(4096, (_buffer?.Length ?? 0) * 2))));
                Span.CopyTo(larger);
                if (_buffer is not null) ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = larger;
            }
            bytes.CopyTo(_buffer.AsSpan(Length));
            Length += bytes.Length;
            return true;
        }

        public void Clear() => Length = 0;

        public void Dispose()
        {
            if (_buffer is not null) ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = null;
            Length = 0;
        }
    }
}
