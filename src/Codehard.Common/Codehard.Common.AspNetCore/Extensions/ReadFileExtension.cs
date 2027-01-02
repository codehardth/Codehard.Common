using Microsoft.AspNetCore.Http;

namespace Codehard.Common.AspNetCore.Extensions;

/// <summary>
/// Read file extension.
/// </summary>
public static class ReadFileExtension
{
    /// <summary>
    /// Reads the entire form file into a byte array, pre-sizing the buffer when <see cref="IFormFile.Length"/> is known.
    /// </summary>
    /// <remarks>
    /// Buffering very large files (hundreds of MB or GB) into a single <see cref="byte"/> array increases memory usage
    /// and places allocations on the Large Object Heap. Prefer <see cref="IFormFile.CopyToAsync(Stream, CancellationToken)"/>
    /// or <see cref="IFormFile.OpenReadStream"/> to stream large files without loading them into memory, or
    /// <see cref="ReadFileAsync(IFormFile, long, CancellationToken)"/> to enforce an upper size limit.
    /// </remarks>
    /// <param name="formFile">The uploaded form file to read.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A byte array containing the file contents.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="formFile"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// The declared file length exceeds <see cref="Array.MaxLength"/>.
    /// </exception>
    public static async Task<byte[]> ReadFileAsync(this IFormFile formFile, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(formFile);

        if (formFile.Length > Array.MaxLength)
        {
            throw new InvalidOperationException(
                $"File length ({formFile.Length} bytes) exceeds the maximum byte array size ({Array.MaxLength} bytes). " +
                $"Use {nameof(IFormFile.CopyToAsync)} or {nameof(IFormFile.OpenReadStream)} to stream large files.");
        }

        var initialCapacity = formFile.Length > 0 ? (int)formFile.Length : 0;
        await using var memoryStream = new MemoryStream(initialCapacity);
        await formFile.CopyToAsync(memoryStream, cancellationToken);
        return ToByteArray(memoryStream);
    }

    /// <summary>
    /// Reads the entire form file into a byte array, enforcing a maximum allowed size.
    /// </summary>
    /// <remarks>
    /// Checks <see cref="IFormFile.Length"/> before allocating and enforces the limit again while copying,
    /// protecting against uploads whose reported length is inaccurate or unknown. Throws
    /// <see cref="BadHttpRequestException"/> with <see cref="StatusCodes.Status413PayloadTooLarge"/> when
    /// <paramref name="maxFileSize"/> is exceeded so ASP.NET Core returns HTTP 413 by default. Apps using
    /// <c>UseExceptionHandler()</c> should configure <c>ExceptionHandlerOptions.StatusCodeSelector</c> to
    /// preserve the 413 status code. For files larger than <see cref="Array.MaxLength"/> or to avoid buffering
    /// the entire file in memory, use <see cref="IFormFile.CopyToAsync(Stream, CancellationToken)"/> or
    /// <see cref="IFormFile.OpenReadStream"/>.
    /// </remarks>
    /// <param name="formFile">The uploaded form file to read.</param>
    /// <param name="maxFileSize">The maximum number of bytes allowed to be read. Must be greater than zero.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A byte array containing the file contents.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="formFile"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxFileSize"/> is less than or equal to zero.</exception>
    /// <exception cref="BadHttpRequestException">
    /// The declared or actual file size exceeds <paramref name="maxFileSize"/> (HTTP 413 Payload Too Large).
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The declared or actual file size exceeds <see cref="Array.MaxLength"/>.
    /// </exception>
    public static async Task<byte[]> ReadFileAsync(
        this IFormFile formFile,
        long maxFileSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(formFile);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFileSize);

        if (formFile.Length > maxFileSize)
        {
            throw new BadHttpRequestException(
                $"File length ({formFile.Length} bytes) exceeds the maximum allowed size ({maxFileSize} bytes).",
                StatusCodes.Status413PayloadTooLarge);
        }

        if (formFile.Length > Array.MaxLength)
        {
            throw new InvalidOperationException(
                $"File length ({formFile.Length} bytes) exceeds the maximum byte array size ({Array.MaxLength} bytes). " +
                $"Use {nameof(IFormFile.CopyToAsync)} or {nameof(IFormFile.OpenReadStream)} to stream large files.");
        }

        var initialCapacity = formFile.Length > 0 ? (int)formFile.Length : 0;
        await using var memoryStream = new MemoryStream(initialCapacity);
        await using var boundedStream = new SizeLimitingStream(memoryStream, maxFileSize);
        await formFile.CopyToAsync(boundedStream, cancellationToken);
        return ToByteArray(memoryStream);
    }

    private static byte[] ToByteArray(MemoryStream memoryStream)
    {
        if (memoryStream.TryGetBuffer(out var segment) &&
            segment.Array is not null &&
            segment.Offset == 0 &&
            segment.Count == segment.Array.Length)
        {
            return segment.Array;
        }

        return memoryStream.ToArray();
    }

    private sealed class SizeLimitingStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _maxFileSize;
        private long _bytesWritten;

        public SizeLimitingStream(Stream inner, long maxFileSize)
        {
            _inner = inner;
            _maxFileSize = maxFileSize;
        }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            EnsureWithinLimit(count);
            _inner.Write(buffer, offset, count);
            _bytesWritten += count;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            EnsureWithinLimit(buffer.Length);
            _inner.Write(buffer);
            _bytesWritten += buffer.Length;
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            EnsureWithinLimit(count);
            await _inner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken);
            _bytesWritten += count;
        }

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            EnsureWithinLimit(buffer.Length);
            await _inner.WriteAsync(buffer, cancellationToken);
            _bytesWritten += buffer.Length;
        }

        public override void WriteByte(byte value)
        {
            EnsureWithinLimit(1);
            _inner.WriteByte(value);
            _bytesWritten += 1;
        }

        private void EnsureWithinLimit(long count)
        {
            if (count > _maxFileSize - _bytesWritten)
            {
                throw new BadHttpRequestException(
                    $"File size exceeds the maximum allowed size ({_maxFileSize} bytes).",
                    StatusCodes.Status413PayloadTooLarge);
            }

            if (count > Array.MaxLength - _bytesWritten)
            {
                throw new InvalidOperationException(
                    $"File size exceeds the maximum byte array size ({Array.MaxLength} bytes). " +
                    $"Use {nameof(IFormFile.CopyToAsync)} or {nameof(IFormFile.OpenReadStream)} to stream large files.");
            }
        }
    }
}