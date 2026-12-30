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
    public void NullSequenceReturnsNone()
    {
        IEnumerable<int>? numbers = null;
        IEnumerable<string>? names = null;

        Assert.True(numbers.FirstOrNone().IsNone);
        Assert.True(names.FirstOrNone().IsNone);
    }

    [Fact]
    public void NullSequenceWithPredicateReturnsNoneWithoutCallingPredicate()
    {
        IEnumerable<int>? numbers = null;
        IEnumerable<string>? names = null;

        Assert.True(numbers.FirstOrNone(_ => throw new InvalidOperationException()).IsNone);
        Assert.True(names.FirstOrNone(_ => throw new InvalidOperationException()).IsNone);
    }

    [Fact]
    public void PredicateSkipsNullElementsAndStopsAtFirstMatch()
    {
        var values = new string?[] { null, "skip", "match", "later" };
        var visited = new List<string?>();

        var result = values.FirstOrNone(value =>
        {
            visited.Add(value);
            return value == "match";
        });

        Assert.Equal(Some<string?>("match"), result);
        Assert.Equal(new[] { "skip", "match" }, visited);
    }

    [Fact]
    public void PredicatePreservesMatchingZero() =>
        Assert.Equal(Some(0), new[] { 1, 0, 2 }.FirstOrNone(n => n % 2 == 0));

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
