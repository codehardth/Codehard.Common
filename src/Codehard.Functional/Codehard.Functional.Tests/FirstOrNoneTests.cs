namespace Codehard.Functional.Tests;

public class FirstOrNoneTests
{
    [Fact]
    public void EmptyIntegersReturnNone() =>
        Assert.True(System.Array.Empty<int>().FirstOrNone().IsNone);

    [Fact]
    public void EmptyGuidsReturnNone() =>
        Assert.True(System.Array.Empty<Guid>().FirstOrNone().IsNone);

    [Fact]
    public void EmptyStringsReturnNone() =>
        Assert.True(System.Array.Empty<string>().FirstOrNone().IsNone);

    [Fact]
    public void NullFirstElementDoesNotSkipToNextElement() =>
        Assert.True(new string?[] { null, "later" }.FirstOrNone().IsNone);

    [Fact]
    public void RealDefaultValuesArePresent()
    {
        Assert.Equal(Some(0), new[] { 0, 7 }.FirstOrNone());
        Assert.Equal(Some(Guid.Empty), new[] { Guid.Empty }.FirstOrNone());
    }

    [Fact]
    public void NullSequenceIsRejected() =>
        Assert.Throws<ArgumentNullException>(() => ((IEnumerable<int>)null!).FirstOrNone());

    [Fact]
    public void StopsAfterFirstAndDisposesIterator()
    {
        var disposed = false;

        IEnumerable<int> Items()
        {
            try
            {
                yield return 42;
                throw new InvalidOperationException("Read past the first item");
            }
            finally
            {
                disposed = true;
            }
        }

        Assert.Equal(Some(42), Items().FirstOrNone());
        Assert.True(disposed);
    }
}
