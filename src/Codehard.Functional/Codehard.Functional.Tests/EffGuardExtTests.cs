using static Codehard.Functional.Prelude;

namespace Codehard.Functional.Tests;

public class EffGuardExtTests
{
    [Fact]
    public void WhenGuardNoneOnSomeValue_ShouldStayOnSuccCase()
    {
        // Act
        var eff =
            EffOption(() => (int?)1)
                .GuardNotNone("There is something wrong");
            
        var fin = eff.Run();

        // Assert
        var a = fin.ThrowIfFail();

        Assert.Equal(1, a);
    }

    [Fact]
    public void WhenGuardNoneOnNullValue_ShouldGoToFailCase()
    {
        // Act
        var eff =
            EffOption(() => (int?)null)
                .GuardNotNone("There is no value");

        var fin = eff.Run();

        // Assert
        Assert.False(fin.IsSucc);
    }
    
    [Fact]
    public async Task WhenGuardNoneOnSomeValueAsync_ShouldStayOnSuccCase()
    {
        // Act
        var eff =
            EffOption(() => ValueTask.FromResult((int?)1))
                .GuardNotNone("There is something wrong");
            
        var fin = await eff.RunAsync();

        // Assert
        var a = fin.ThrowIfFail();

        Assert.Equal(1, a);
    }

    [Fact]
    public async Task WhenGuardNoneOnNullValueAsync_ShouldGoToFailCase()
    {
        // Act
        var eff =
            EffOption(() => ValueTask.FromResult((int?)null))
                .GuardNotNone("There is no value");

        var fin = await eff.RunAsync();

        // Assert
        Assert.False(fin.IsSucc);
    }

    [Fact]
    public void GuardNotNoneAcceptsNoArgumentAndPreservesExplicitError()
    {
        var missing = EffOption(() => (int?)null);
        var error = Error.New("missing order");

        Assert.Equal(7, EffOption(() => (int?)7).GuardNotNone().Run().ThrowIfFail());
        Assert.True(missing.GuardNotNone().Run().IsFail);
        Assert.True(missing.GuardNotNone(error).Run().Match(_ => false, e => e == error));
    }
}
