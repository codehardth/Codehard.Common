using Codehard.Common.AspNetCore.Extensions;
using Microsoft.AspNetCore.Http;
using Moq;

namespace Codehard.Common.AspNetCore.Tests;

public class ReadFileExtensionTest
{
    [Fact]
    public async Task ReadFileAsync_ShouldReturnByteArray()
    {
        // Arrange
        var formFile = new Mock<IFormFile>();
        var cancellationToken = new CancellationToken();
        var content = "Hello World from a Fake File";
        var ms = new MemoryStream();
        var writer = new StreamWriter(ms);
        await writer.WriteAsync(content);
        await writer.FlushAsync();
        ms.Position = 0;
        formFile.Setup(file => file.CopyToAsync(It.IsAny<Stream>(), cancellationToken))
                .Callback<Stream, CancellationToken>((stream, token) => ms.CopyTo(stream))
                .Returns(Task.CompletedTask);

        // Act
        var result = await formFile.Object.ReadFileAsync(cancellationToken);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(ms.Length, result.Length);
        Assert.IsType<byte[]>(result);
    }

    [Fact]
    public async Task ReadFileAsync_WithKnownLength_ShouldReturnExactContent()
    {
        // Arrange
        var expected = new byte[128 * 1024];
        new Random(42).NextBytes(expected);
        using var stream = new MemoryStream(expected);
        IFormFile formFile = new FormFile(stream, 0, expected.Length, "file", "large.bin");

        // Act
        var result = await formFile.ReadFileAsync(CancellationToken.None);

        // Assert
        Assert.Equal(expected, result);
    }

    [Fact]
    public async Task ReadFileAsync_WithEmptyFile_ShouldReturnEmptyByteArray()
    {
        // Arrange
        using var stream = new MemoryStream();
        IFormFile formFile = new FormFile(stream, 0, 0, "file", "empty.bin");

        // Act
        var result = await formFile.ReadFileAsync(CancellationToken.None);

        // Assert
        Assert.Empty(result);
    }

    [Fact]
    public async Task ReadFileAsync_WhenFormFileIsNull_ShouldThrowArgumentNullException()
    {
        // Arrange
        IFormFile? formFile = null;

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(() => formFile!.ReadFileAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ReadFileAsync_WhenDeclaredLengthExceedsArrayMaxLength_ShouldThrowInvalidOperationException()
    {
        // Arrange
        var formFile = new Mock<IFormFile>();
        formFile.SetupGet(file => file.Length).Returns((long)Array.MaxLength + 1);

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(() => formFile.Object.ReadFileAsync(CancellationToken.None));
        formFile.Verify(file => file.CopyToAsync(It.IsAny<Stream>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReadFileAsync_WithMaxFileSize_WhenWithinLimit_ShouldReturnByteArray()
    {
        // Arrange
        var expected = "within limit"u8.ToArray();
        using var stream = new MemoryStream(expected);
        IFormFile formFile = new FormFile(stream, 0, expected.Length, "file", "ok.txt");

        // Act
        var result = await formFile.ReadFileAsync(expected.Length, CancellationToken.None);

        // Assert
        Assert.Equal(expected, result);
    }

    [Fact]
    public async Task ReadFileAsync_WithMaxFileSize_WhenDeclaredLengthExceedsLimit_ShouldThrowBeforeCopy()
    {
        // Arrange
        var formFile = new Mock<IFormFile>();
        formFile.SetupGet(file => file.Length).Returns(100);

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(() => formFile.Object.ReadFileAsync(50, CancellationToken.None));
        formFile.Verify(file => file.CopyToAsync(It.IsAny<Stream>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReadFileAsync_WithMaxFileSize_WhenStreamedBytesExceedLimit_ShouldThrowInvalidOperationException()
    {
        // Arrange
        var payload = new byte[128];
        var formFile = new Mock<IFormFile>();
        formFile.SetupGet(file => file.Length).Returns(0);
        formFile.Setup(file => file.CopyToAsync(It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
                .Callback<Stream, CancellationToken>((stream, _) => stream.Write(payload, 0, payload.Length))
                .Returns(Task.CompletedTask);

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(() => formFile.Object.ReadFileAsync(64, CancellationToken.None));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task ReadFileAsync_WithNonPositiveMaxFileSize_ShouldThrowArgumentOutOfRangeException(long maxFileSize)
    {
        // Arrange
        using var stream = new MemoryStream();
        IFormFile formFile = new FormFile(stream, 0, 0, "file", "empty.bin");

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => formFile.ReadFileAsync(maxFileSize, CancellationToken.None));
    }

    [Fact]
    public async Task ReadFileChunksAsync_ShouldStreamFileInBoundedChunks()
    {
        // Arrange
        const int bufferSize = 16 * 1024;
        var expected = new byte[256 * 1024];
        new Random(99).NextBytes(expected);
        using var stream = new MemoryStream(expected);
        IFormFile formFile = new FormFile(stream, 0, expected.Length, "file", "stream.bin");
        using var collected = new MemoryStream(expected.Length);
        var chunkCount = 0;

        // Act
        await formFile.ReadFileChunksAsync(
            (chunk, _) =>
            {
                Assert.True(chunk.Length <= bufferSize);
                collected.Write(chunk.Span);
                chunkCount++;
                return ValueTask.CompletedTask;
            },
            bufferSize,
            CancellationToken.None);

        // Assert
        Assert.True(chunkCount > 1);
        Assert.Equal(expected, collected.ToArray());
    }

    [Fact]
    public async Task ReadFileChunksAsync_WhenArgumentsInvalid_ShouldThrow()
    {
        // Arrange
        using var stream = new MemoryStream();
        IFormFile formFile = new FormFile(stream, 0, 0, "file", "empty.bin");
        IFormFile? nullFile = null;
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> handler = (_, _) => ValueTask.CompletedTask;

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(() => nullFile!.ReadFileChunksAsync(handler));
        await Assert.ThrowsAsync<ArgumentNullException>(() => formFile.ReadFileChunksAsync(null!));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => formFile.ReadFileChunksAsync(handler, 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => formFile.ReadFileChunksAsync(handler, -10));
    }

    [Fact]
    public async Task ReadFileChunksAsync_WhenCancelled_ShouldThrowOperationCanceledException()
    {
        // Arrange
        var data = new byte[1024];
        using var stream = new MemoryStream(data);
        IFormFile formFile = new FormFile(stream, 0, data.Length, "file", "cancel.bin");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act & Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => formFile.ReadFileChunksAsync((_, _) => ValueTask.CompletedTask, 256, cts.Token));
    }
}