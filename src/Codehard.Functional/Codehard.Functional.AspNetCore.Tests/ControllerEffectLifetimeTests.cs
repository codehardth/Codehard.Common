using LanguageExt;
using Microsoft.AspNetCore.Mvc;
using static LanguageExt.Prelude;

namespace Codehard.Functional.AspNetCore.Tests;

public class ControllerEffectLifetimeTests
{
    private sealed class Resource : IDisposable
    {
        public int Disposals { get; private set; }

        public void Dispose() => Disposals++;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunToResultDisposesResourceOnce(bool fail)
    {
        var resource = new Resource();
        var effect = Eff<int>.LiftIO(use(() => resource).Map(r =>
            fail ? throw new InvalidOperationException("test failure") : r.Disposals));

        var result = effect.RunToResult();

        AssertResult(result, fail);
        Assert.Equal(1, resource.Disposals);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RunToResultAsyncDisposesResourceOnce(bool fail, bool cancel)
    {
        using var cts = new CancellationTokenSource();
        var resource = new Resource();
        var effect = Eff<int>.LiftIO(use(() => resource).Bind(r => IO.liftAsync<int>(async env =>
        {
            await Task.Yield();

            if (fail)
            {
                throw new InvalidOperationException("test failure");
            }

            if (cancel)
            {
                cts.Cancel();
                env.Token.ThrowIfCancellationRequested();
            }

            return r.Disposals;
        })));

        var result = await effect.RunToResultAsync(cancellationToken: cts.Token);

        AssertResult(result, fail || cancel);
        Assert.Equal(cancel, cts.IsCancellationRequested);
        Assert.Equal(1, resource.Disposals);
    }

    private static void AssertResult(IActionResult result, bool failed)
    {
        if (failed)
        {
            Assert.IsType<ErrorWrapperActionResult>(result);
        }
        else
        {
            // The effect reads the disposal count while its resource is still in scope.
            Assert.Equal(0, Assert.IsType<ObjectResult>(result).Value);
        }
    }
}
