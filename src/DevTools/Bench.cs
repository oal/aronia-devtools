using System.Diagnostics;

namespace Aronia.DevTools;

/// <summary>Scrolls the grid for some seconds in a real window and prints what it cost.</summary>
public static class Bench
{
    public static void Run(MainWindow window)
    {
        var start = Process.GetCurrentProcess().StartTime;
        List<double> frames = [], draws = [], jumps = [];
        TimeSpan? before = null;
        var (opened, first, ready, waited, collections, paused, allocated, half) = (0.0, "", 0.0, 0, 0, TimeSpan.Zero, 0L, 0L);
        window.Opened += (_, _) => window.RequestAnimationFrame(Frame);

        void Frame(TimeSpan now)
        {
            if (opened == 0) { (opened, first) = ((DateTime.Now - start).TotalMilliseconds, Memory()); }
            var place = window.Content_;
            // The grid is measured with everything loaded, but a table that never comes must not hang the run.
            if (place.Table is not { Loading.Complete: true } || place.Grid.Count == 0 || place.Busy)
            {
                if (++waited > 6000 || (DateTime.Now - start).TotalSeconds > 40) { Console.WriteLine("The entries never came."); Environment.ExitCode = 1; window.Close(); return; }
                window.RequestAnimationFrame(Frame);
                return;
            }
            if (ready == 0)
            {
                // The made-up content is new to the collector, and moving it would count against the first frames.
                GC.Collect();
                ready = (DateTime.Now - start).TotalMilliseconds;
                Console.WriteLine($"first frame {opened:0} ms after the process started, {first}; {place.Table.Count:N0} entries read after {ready:0} ms, {Memory()}, window {window.Bounds.Width:0} by {window.Bounds.Height:0}");
                (collections, paused, allocated) = (GC.CollectionCount(0), GC.GetTotalPauseDuration(), GC.GetTotalAllocatedBytes());
            }
            if (before is not null)
            {
                frames.Add((now - before.Value).TotalMilliseconds);
                if (frames.Count == 300) { half = GC.GetTotalAllocatedBytes(); }
                (frames.Count <= 300 ? draws : jumps).Add(place.Grid.LastRenderMs);
            }
            before = now;
            var g = place.Grid;
            if (frames.Count < 600)
            {
                g.ScrollTo(g.MaxX * (0.5 + 0.5 * Math.Sin(frames.Count / 60.0)), frames.Count < 300 ? g.ScrollY + 170 : g.MaxY * ((frames.Count * 37 % 300) / 300.0));
                window.RequestAnimationFrame(Frame);
                return;
            }
            Console.WriteLine($"   after 600 frames {Memory()}, {GC.CollectionCount(0) - collections} collections that took {(GC.GetTotalPauseDuration() - paused).TotalMilliseconds:0} ms, {(half - allocated) / 300 >> 10} KB a frame scrolling and {(GC.GetTotalAllocatedBytes() - half) / 300 >> 10} KB jumping");
            Console.WriteLine($"   between frames                     {At(frames)}");
            Console.WriteLine($"   drawing, scrolling 7 rows a frame  {At(draws)}");
            Console.WriteLine($"   drawing, jumping to another page   {At(jumps)}");
            window.Close();
        }

        static string At(List<double> l)
        {
            var slowest = l.IndexOf(l.Max());
            l = [.. l.Order()];
            return $"median {l[l.Count / 2]:0.00}, p99 {l[l.Count * 99 / 100]:0.00}, worst {l[^1]:0.00} ms (number {slowest})";
        }
        static string Memory()
        {
            if (!OperatingSystem.IsLinux()) { using var p = Process.GetCurrentProcess(); return (p.WorkingSet64 >> 20) + " MB"; }
            int Read(string name) => int.Parse(File.ReadLines("/proc/self/status").First(l => l.StartsWith(name))[name.Length..].Replace("kB", "")) / 1024;
            return $"{Read("VmRSS:")} MB ({Read("RssAnon:")} its own)";
        }
    }
}
