using System.Collections.Concurrent;
using UIAutomationMcp.ComInterop;

namespace UIAutomationMcp.Tests;

/// <summary>
/// Covers the ordering, limit and failure rules of the parallel per-window desktop search,
/// independent of UI Automation.
/// </summary>
public sealed class OrderedWindowSearchTests
{
    [Theory]
    [InlineData(1, new[] { 1, 0, 0 })]
    [InlineData(4, new[] { 2, 2, 0 })]
    [InlineData(100, new[] { 2, 3, 4 })]
    public void ResultsKeepWindowOrderAndEachWindowReadsOnlyWhatIsStillMissing(int limit, int[] expectedReads)
    {
        int[] counts = [2, 3, 4];
        var searches = new FakeWindowSearch[counts.Length];
        using var allStarted = new Barrier(counts.Length);
        var ranTogether = new bool[counts.Length];

        var results = OrderedWindowSearch.Run(
            counts.Length,
            limit,
            window =>
            {
                ranTogether[window] = allStarted.SignalAndWait(TimeSpan.FromSeconds(10));
                // The first window reports last, so later windows must wait for its count.
                Thread.Sleep((counts.Length - window) * 30);
                return searches[window] = new FakeWindowSearch(window, counts[window]);
            },
            ApartmentState.MTA);

        var expected = counts
            .SelectMany((count, window) => Enumerable.Range(0, count).Select(item => $"{window}:{item}"))
            .Take(limit);
        Assert.Equal(expected, results);
        Assert.All(ranTogether, Assert.True);
        Assert.Equal(expectedReads, searches.Select(search => search.Reads));
        Assert.All(searches, search => Assert.Equal(search.StartedOn, search.DisposedOn));
    }

    [Fact]
    public void AFailingWindowIsReportedAfterEveryWindowWasReleased()
    {
        var searches = new ConcurrentBag<FakeWindowSearch>();

        var error = Assert.Throws<InvalidOperationException>(() => OrderedWindowSearch.Run(
            3,
            10,
            window =>
            {
                var search = new FakeWindowSearch(window, 2, failOnRead: window == 1);
                searches.Add(search);
                return search;
            },
            ApartmentState.MTA));

        Assert.Equal("read failed in window 1", error.Message);
        Assert.Equal(3, searches.Count);
        Assert.All(searches, search => Assert.NotEqual(0, search.DisposedOn));
    }

    private sealed class FakeWindowSearch(int window, int count, bool failOnRead = false) : IWindowSearch<string>
    {
        public int StartedOn { get; } = Environment.CurrentManagedThreadId;

        public int DisposedOn { get; private set; }

        public int Reads { get; private set; }

        public int Count => count;

        public string Read(int index)
        {
            Reads++;
            return failOnRead ? throw new InvalidOperationException($"read failed in window {window}") : $"{window}:{index}";
        }

        public void Dispose() => DisposedOn = Environment.CurrentManagedThreadId;
    }
}
