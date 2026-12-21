// Copyright (c) University of Washington 2026. Licensed under the MIT License.

using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;

namespace MARS.IO;

/// <summary>
/// Passes an indexed mzML through to a file and puts right the two numbers in its trailer,
/// <c>indexListOffset</c> and <c>fileChecksum</c>.
/// </summary>
/// <remarks>
/// <para>
/// The mzML itself is pwiz's. As of the commit pinned in <c>dotnet/pwiz-sharp.json</c> its
/// writer records both of these slightly wrong, because <c>XmlWriter</c> holds output back:
/// </para>
/// <list type="bullet">
/// <item><description>
/// <c>indexListOffset</c> is taken before the line break and indentation that precede
/// <c>&lt;indexList</c> are written, so it names the whitespace rather than the element. A
/// reader that seeks there and expects the tag does not find it.
/// </description></item>
/// <item><description>
/// The SHA-1 is taken before the closing <c>&gt;</c> of <c>&lt;fileChecksum&gt;</c> is written.
/// mzML defines the digest as covering everything up to and including that tag, so every file
/// fails verification.
/// </description></item>
/// </list>
/// <para>
/// Corrected on the way past rather than by reopening the file, since the digest covers every
/// byte and reading several gigabytes back would cost as much again as writing them. Nothing
/// ahead of the trailer is altered. When pwiz records both correctly this changes nothing,
/// so it can stay until then without needing to be timed against a pin bump.
/// </para>
/// </remarks>
public sealed class MzMLTrailerStream : Stream
{
    /// <summary>
    /// Bytes kept back from the file until <see cref="Complete"/>. The trailer is under 200
    /// bytes; the rest is room.
    /// </summary>
    private const int Held = 4096;

    private static readonly byte[] IndexListTag = "<indexList "u8.ToArray();
    private static readonly byte[] OffsetOpen = "<indexListOffset>"u8.ToArray();
    private static readonly byte[] OffsetClose = "</indexListOffset>"u8.ToArray();
    private static readonly byte[] ChecksumOpen = "<fileChecksum>"u8.ToArray();
    private static readonly byte[] ChecksumClose = "</fileChecksum>"u8.ToArray();

    private readonly Stream _inner;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);

    private byte[] _buffer = new byte[1 << 16];
    private int _count;
    private long _emitted;
    private long _indexListAt = -1;
    private bool _complete;

    /// <param name="inner">Where the mzML goes. The caller owns it.</param>
    public MzMLTrailerStream(Stream inner) => _inner = inner ?? throw new ArgumentNullException(nameof(inner));

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => _emitted + _count;

    public override long Position
    {
        get => Length;
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> bytes)
    {
        if (_complete) throw new InvalidOperationException("The trailer has already been written.");

        int needed = _count + bytes.Length;
        if (needed > _buffer.Length) Array.Resize(ref _buffer, Math.Max(needed, _buffer.Length * 2));

        // Start early enough to catch a tag split between two writes.
        int from = Math.Max(0, _count - IndexListTag.Length + 1);
        bytes.CopyTo(_buffer.AsSpan(_count));
        _count = needed;

        // An angle bracket in an attribute or in text is escaped, so this can only be the
        // element itself. The trailing space keeps indexListOffset from matching.
        int at = _buffer.AsSpan(from, _count - from).LastIndexOf(IndexListTag);
        if (at >= 0) _indexListAt = _emitted + from + at;

        // In blocks, so that a run of small writes does not shuffle the tail down every time.
        if (_count >= _buffer.Length / 2 && _count > Held) Emit(_count - Held);
    }

    /// <summary>Writes the bytes still held back, with the trailer corrected.</summary>
    public void Complete()
    {
        if (_complete) return;
        _complete = true;

        ReadOnlySpan<byte> tail = _buffer.AsSpan(0, _count);
        int offsetAt = tail.LastIndexOf(OffsetOpen);
        int offsetEnd = tail.LastIndexOf(OffsetClose);
        int checksumAt = tail.LastIndexOf(ChecksumOpen);
        int checksumEnd = tail.LastIndexOf(ChecksumClose);

        // Not an indexed mzML, or not one shaped as expected: leave it exactly as it came.
        if (_indexListAt < 0 || offsetAt < 0 || offsetEnd < offsetAt ||
            checksumAt < offsetEnd || checksumEnd < checksumAt)
        {
            _inner.Write(tail);
            return;
        }

        Span<byte> digits = stackalloc byte[20];
        _indexListAt.TryFormat(digits, out int length, default, CultureInfo.InvariantCulture);

        Hashed(tail[..(offsetAt + OffsetOpen.Length)]);
        Hashed(digits[..length]);
        Hashed(tail[offsetEnd..(checksumAt + ChecksumOpen.Length)]);

        string digest = Convert.ToHexString(_hash.GetHashAndReset()).ToLowerInvariant();
        _inner.Write(System.Text.Encoding.ASCII.GetBytes(digest));
        _inner.Write(tail[checksumEnd..]);
    }

    private void Emit(int count)
    {
        Hashed(_buffer.AsSpan(0, count));
        _emitted += count;
        _count -= count;
        Buffer.BlockCopy(_buffer, count, _buffer, 0, _count);
    }

    private void Hashed(ReadOnlySpan<byte> bytes)
    {
        _hash.AppendData(bytes);
        _inner.Write(bytes);
    }

    /// <summary>Does nothing: what is held back is held back until <see cref="Complete"/>.</summary>
    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _hash.Dispose();
        base.Dispose(disposing);
    }
}
