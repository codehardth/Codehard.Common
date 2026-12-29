using static Codehard.Functional.Prelude;

namespace Codehard.Functional.Tests;

public class ParallelTests
{
    public class LogifyStub
    {
        private readonly SemaphoreSlim semaphore;

        public LogifyStub()
        {
            this.semaphore = new SemaphoreSlim(1);
        }

        public int InvokeCount { get; private set; }

        public async Task<Unit> LogAsync(object? value)
        {
            ArgumentNullException.ThrowIfNull(value);

            await this.semaphore.WaitAsync();

            Console.WriteLine(value);

            this.InvokeCount++;

            this.semaphore.Release();

            return unit;
        }
    }

    [Theory]
    [InlineData(10)]
    [InlineData(100)]
    [InlineData(1000)]
    public async Task WhenIterateMultipleEffectsInParallel_ShouldSucceed(int count)
    {
        // Arrange
        var logger = new LogifyStub();

        var effs =
            Enumerable.Range(0, count)
                .Select(i => liftEff(async () => await logger.LogAsync(i)))
                .ToArray();

        // Act
        var fin = await IterParallel(effs).RunAsync();

        // Assert
        Assert.Equal(count, logger.InvokeCount);
        Assert.True(fin.IsSucc);
    }

    [Fact]
    public async Task WhenIterateMultipleEffectsInParallel_ThenExceptionOccurred_ShouldFail()
    {
        // Arrange
        var logger = new LogifyStub();

        var effs =
            Enumerable.Range(0, 3)
                .Select(_ => liftEff(async () => await logger.LogAsync(null)))
                .ToArray();

        // Act
        var fin = await IterParallel(effs).RunAsync();

        // Assert
        Assert.True(fin.IsFail);
    }

    [Fact]
    public async Task IterParallelStartsBothEffectsBeforeEitherCompletesAndForwardsToken()
    {
        using var source = new CancellationTokenSource();
        using var env = EnvIO.New(token: source.Token);
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;

        async Task<int> Work(CancellationToken token)
        {
            Assert.Equal(env.Token, token);
            if (Interlocked.Increment(ref started) == 2)
                bothStarted.TrySetResult();

            await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            return 1;
        }

        Eff<int> work = liftIO(io => Work(io.Token));
        var program = IterParallel(work, work);
        Assert.Equal(0, started);
        (await program.RunAsync(env)).ThrowIfFail();
        Assert.Equal(2, started);
    }

    [Fact]
    public async Task IterParallelKeepsAllErrors()
    {
        var result = await IterParallel(
            FailEff<int>(Error.New("first")), SuccessEff(1), FailEff<int>(Error.New("last"))).RunAsync();

        var message = result.Match(_ => string.Empty, error => error.ToString());
        Assert.Contains("first", message);
        Assert.Contains("last", message);
    }
}
