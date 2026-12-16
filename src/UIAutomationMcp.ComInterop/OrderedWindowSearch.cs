using System.Runtime.ExceptionServices;

namespace UIAutomationMcp.ComInterop;

/// <summary>
/// The matches one window search found. <see cref="Read"/> and <see cref="IDisposable.Dispose"/>
/// run on the thread that started the search.
/// </summary>
internal interface IWindowSearch<out T> : IDisposable
{
    int Count { get; }

    T Read(int index);
}

/// <summary>
/// Runs one search per window at the same time and joins the results as if the windows had
/// been searched one after another: window order is kept, at most <c>limit</c> results are
/// returned, and each window reads only as many of its matches as are still missing once the
/// windows before it have reported how many they found.
/// </summary>
internal static class OrderedWindowSearch
{
    public static List<T> Run<T>(int windowCount, int limit, Func<int, IWindowSearch<T>> start, ApartmentState apartment)
    {
        var counts = new int[windowCount];
        var counted = new ManualResetEventSlim[windowCount];
        var windowResults = new List<T>[windowCount];
        var failures = new Exception?[windowCount];
        var threads = new Thread[windowCount];
        for (var index = 0; index < windowCount; index++)
        {
            counted[index] = new ManualResetEventSlim();
            windowResults[index] = [];
        }

        try
        {
            for (var index = 0; index < windowCount; index++)
            {
                var window = index;
                threads[window] = new Thread(() =>
                {
                    IWindowSearch<T>? search = null;
                    try
                    {
                        try
                        {
                            search = start(window);
                            counts[window] = search.Count;
                        }
                        finally
                        {
                            counted[window].Set();
                        }

                        var quota = limit;
                        for (var earlier = 0; earlier < window && quota > 0; earlier++)
                        {
                            counted[earlier].Wait();
                            quota -= counts[earlier];
                        }

                        var take = Math.Min(counts[window], quota);
                        for (var item = 0; item < take; item++)
                        {
                            windowResults[window].Add(search.Read(item));
                        }
                    }
                    catch (Exception ex)
                    {
                        failures[window] = ex;
                    }
                    finally
                    {
                        search?.Dispose();
                    }
                });
                threads[window].SetApartmentState(apartment);
                threads[window].Start();
            }
        }
        finally
        {
            foreach (var thread in threads)
            {
                if (thread is not null && thread.ThreadState != ThreadState.Unstarted)
                {
                    thread.Join();
                }
            }

            foreach (var signal in counted)
            {
                signal.Dispose();
            }
        }

        if (failures.FirstOrDefault(failure => failure is not null) is { } failure)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        var results = windowResults.SelectMany(found => found).ToList();
        return results.Count > limit ? results.GetRange(0, Math.Max(0, limit)) : results;
    }
}
