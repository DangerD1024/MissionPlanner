namespace MissionPlanner.App.Core.ViewModels.SetupScreens.Tracker;

/// <summary>
/// "Find Trim Pan (Sik Radio)" (TrackerGeneric.tm1_Tick): turns the tracker through half its pan range in 30°
/// steps, then ±30° in 5° steps, then ±5° in 1° steps around the best, keeping the pan trim where the local
/// SiK radio heard the vehicle best (signal to noise). The tracker keeps pointing as set while it runs, so it
/// should be aimed at a vehicle that is not moving.
/// </summary>
public static class PanTrimSearch
{
    public static readonly TimeSpan FirstSettle = TimeSpan.FromSeconds(4);
    public static readonly TimeSpan StepSettle = TimeSpan.FromSeconds(2);

    /// <returns>The trim with the best signal, which <paramref name="setTrim"/> was last given.</returns>
    public static async Task<int> FindAsync(int currentTrim, int panRange, Action<int> setTrim, Func<float> snr,
        Func<TimeSpan, CancellationToken, Task> delay, CancellationToken cancel = default)
    {
        var best = await ScanAsync(currentTrim - panRange / 4, currentTrim + panRange / 4 - 1, 30, setTrim, snr, delay, cancel);
        best = await ScanAsync(best - 30, best + 30, 5, setTrim, snr, delay, cancel);
        best = await ScanAsync(best - 5, best + 5, 1, setTrim, snr, delay, cancel);
        setTrim(best);
        return best;
    }

    private static async Task<int> ScanAsync(int start, int end, int step, Action<int> setTrim, Func<float> snr,
        Func<TimeSpan, CancellationToken, Task> delay, CancellationToken cancel)
    {
        setTrim(start);
        await delay(FirstSettle, cancel);

        var best = start;
        var bestSnr = float.MinValue;
        for (var n = start; n < end; n += step)
        {
            setTrim(n);
            await delay(StepSettle, cancel);
            var s = snr();
            if (s > bestSnr)
            {
                best = n;
                bestSnr = s;
            }
        }

        return best;
    }
}
