using System.Text;
using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Aronia.DevTools.Host;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Xunit;

namespace Aronia.DevTools.Checks;

/// <summary>The control that shows the project's log.</summary>
public class LogChecks
{
    private static Task Run(Func<Bed, LogView, LogBuffer, Task> check, (int, int)? size = null) => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await ProjectChecks.Open(bed, "example");
        await check(bed, bed.Window.Project.Log, ((DemoDevRun)bed.Window.Project.Dev!).Buffer);
    }, size: size);

    private static void Write(LogBuffer log, string text) => log.Write(Encoding.UTF8.GetBytes(text));
    private static void Many(LogBuffer log, int from, int count) { var s = new StringBuilder(); for (var i = from; i < from + count; i++) { s.Append("[host] info: line ").Append(i).Append('\n'); } Write(log, s.ToString()); }

    /// <summary>Waits until the control has seen the end of the log.</summary>
    private static Task Seen(Bed bed, LogView view, LogBuffer log) => bed.Until(() => view.Page.End == log.End && view.Page.First == log.First && view.Page.Whole, "the lines");

    [Fact]
    public Task A_million_lines_are_drawn_fast_and_take_little_memory() => Run(async (bed, view, log) =>
    {
        static long Memory() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); return GC.GetTotalMemory(true); }
        await bed.Settle();
        var before = Memory();
        await Task.Run(() => DemoProjects.FillLog(log), TestContext.Current.CancellationToken);
        await Seen(bed, view, log);
        Assert.Equal("The first 950,000 lines are no longer kept".Replace("950,000", $"{log.First:N0}"), view.Dropped);
        List<double> frames = [];
        for (var i = 0; i < 300; i++)
        {
            // A few lines at a time, and then from one end to the other.
            view.Page.ScrollTo(i < 150 ? i * 170 : view.Page.MostY * (i * 37 % 150) / 150);
            var drawn = view.Page.Draws;
            await bed.Settle(1);
            Assert.True(view.Page.Draws > drawn);
            frames.Add(view.Page.LastFrameMs);
        }
        frames.Sort();
        view.Filter(LogFilter.Host);
        await Seen(bed, view, log);
        await bed.Settle();
        var more = (Memory() - before) / 1024.0 / 1024;
        TestContext.Current.TestOutputHelper?.WriteLine($"median {frames[150]:0.00} ms, p95 {frames[285]:0.00} ms, worst {frames[^1]:0.00} ms, {more:0.0} MB more");
        Assert.True(frames[150] < 4, $"The median frame took {frames[150]:0.00} ms.");
        Assert.True(more < 15, $"It takes {more:0.0} MB more than an empty log.");
    });

    [Fact]
    public Task Where_the_person_reads_nothing_moves_until_it_is_gone() => Run(async (bed, view, log) =>
    {
        Many(log, 0, 50_000);
        await Seen(bed, view, log);
        Assert.True(view.Page.Follows);
        Assert.Contains("info: line 49999", view.Page.Shown);
        view.Page.ScrollTo(20_000 * LogPage.Line + 7);
        await bed.Settle();
        double? Place(long line) => view.Page.PlaceOf(line) + view.Page.TranslatePoint(default, bed.Window)!.Value.Y;
        var place = Place(20_005);
        for (var i = 0; i < 4; i++)
        {
            Many(log, 50_000 + i * 4_000, 4_000);
            await Seen(bed, view, log);
            Assert.NotNull(view.Dropped);
            Assert.Equal(place, Place(20_005));
        }
        Assert.True(log.First > 10_000);
        Assert.Equal(16_000, view.Page.Fresh);
        Assert.NotNull(bed.Find("16,000 new lines".Replace("16,000", $"{16_000:N0}")));
        // Now the text itself goes, and the oldest line that is kept takes its place.
        Many(log, 66_000, 30_000);
        await Seen(bed, view, log);
        Assert.Equal(log.First, view.Page.FirstShown);
        Assert.Equal(0, view.Page.Y);
        await bed.Click(bed.Find($"{46_000:N0} new lines")!);
        Assert.True(view.Page.Follows);
        Assert.Contains("info: line 95999", view.Page.Shown);
        Assert.Equal(0, view.Page.Fresh);
    });

    [Fact]
    public Task Filters_show_only_their_lines_and_keep_up() => Run(async (bed, view, log) =>
    {
        for (var i = 0; i < 200; i++) { Write(log, $"dev {i}\n[host] info: host {i}\n[web] web {i}\n[host] warn: careful {i}\n[host] fail: broken {i}\n"); }
        await Seen(bed, view, log);
        foreach (var (name, count, text) in ((string, int, string)[])[("Warnings and errors", 400, "broken 199"), ("aronia dev", 200, "dev 199"), ("Host", 600, "broken 199"), ("Front end", 200, "web 199")])
        {
            await bed.Click(bed.Button($"Show: {name}"));
            await Seen(bed, view, log);
            Assert.Equal(count, view.Page.Count);
            Assert.EndsWith(text, view.Page.Shown.Last());
        }
        Write(log, "[web] one more\n[host] not here\n");
        await Seen(bed, view, log);
        Assert.Equal(201, view.Page.Count);
        Assert.Equal("one more", view.Page.Shown.Last());
        // A line that hasn't ended may still become an error.
        view.Filter(LogFilter.Problems);
        Write(log, "[host] fa");
        await Seen(bed, view, log);
        Write(log, "il: at last\n");
        await bed.Until(() => view.Page.Count == 401, "the line that became an error");
        Assert.Equal("fail: at last", view.Page.Shown.Last());
    }, (1280, 800));

    [Fact]
    public Task An_empty_filter_says_so_only_when_all_was_read() => Run(async (bed, view, log) =>
    {
        Assert.Equal("The log is empty until the project starts from here.", view.Empty);
        Many(log, 0, 50_000);
        await Seen(bed, view, log);
        view.Filter(LogFilter.Problems);
        Assert.True(view.Empty is null or "Reading the log");
        await Seen(bed, view, log);
        Assert.Equal("No line that is kept is a warning or an error.", view.Empty);
    });

    [Fact]
    public Task Finding_goes_both_ways_around_the_end_and_through_the_filter() => Run(async (bed, view, log) =>
    {
        for (var i = 0; i < 3000; i++) { Write(log, i % 1000 == 500 ? $"[{(i == 1500 ? "web" : "host")}] info: a Needle {i}\n" : $"[host] info: hay {i}\n"); }
        await Seen(bed, view, log);
        view.Page.ScrollTo(0);
        async Task At(long? number) { await bed.Until(() => !view.Finding, "the search"); Assert.Equal(number, view.Page.Current); }
        await bed.Press(PhysicalKey.F, Bed.Ctrl);
        await bed.Type("needle");
        await At(500);
        Assert.Contains("info: a Needle 500", view.Page.Shown);
        await bed.Press(PhysicalKey.Enter);
        await At(1500);
        await bed.Press(PhysicalKey.F3);
        await At(2500);
        await bed.Press(PhysicalKey.F3);
        await At(500);
        Assert.Equal("From the top", view.Found);
        await bed.Press(PhysicalKey.Enter, Bed.Shift);
        await At(2500);
        Assert.Equal("From the end", view.Found);
        view.Filter(LogFilter.Host);
        await Seen(bed, view, log);
        await bed.Press(PhysicalKey.F3, Bed.Shift);
        await At(500);
        await bed.Type("x");
        await At(null);
        Assert.Equal("Not found", view.Found);
        await bed.Press(PhysicalKey.Escape);
        Assert.True(view.Page.IsFocused);
        Assert.Equal("", view.Found);
    });

    /// <summary>A log whose first search takes until the check lets it go.</summary>
    private sealed class SlowLog : ILog
    {
        public ManualResetEventSlim Gate { get; } = new();
        public volatile bool Stopped;
        public long First => 0;
        public long End => 2;
        public int Read(long from, Span<LogLine> into)
        {
            var n = 0;
            for (; from + n < 2 && n < into.Length; n++) { into[n] = new(from + n, null, LogTone.Plain, from + n == 0 ? "slow" : "fast", false); }
            return n;
        }
        public long? Find(string? text, LogTone atLeast, long from, bool up, CancellationToken ct)
        {
            Assert.False(Avalonia.Threading.Dispatcher.UIThread.CheckAccess());
            if (text == "s") { try { Gate.Wait(ct); } catch (OperationCanceledException) { Stopped = true; throw; } }
            return text == "f" && from <= 1 ? 1 : null;
        }
        public event Action? Changed { add { } remove { } }
    }

    [Fact]
    public Task A_newer_search_stops_the_one_before() => Run(async (bed, view, _) =>
    {
        var log = new SlowLog();
        view.Show(log);
        await bed.Press(PhysicalKey.F, Bed.Ctrl);
        await bed.Type("s");
        Assert.True(view.Finding);
        await bed.Press(PhysicalKey.Backspace);
        await bed.Type("f");
        await bed.Until(() => !view.Finding, "the second search");
        await bed.Until(() => log.Stopped, "the first to stop");
        Assert.Equal((1L, ""), (view.Page.Current, view.Found));
    });

    [Fact]
    public Task Emoji_and_long_lines_select_by_whole_letters() => Run(async (bed, view, log) =>
    {
        var path = "/projects/example/" + new string('d', 180);
        Write(log, $"[host] dotnet watch 🔨 Build FAILED.\n[host] a\tb é e\u0301x 日本 👩‍👩‍👧 end\n[host] dotnet watch ❌ {path}/Program.cs(84,15): error CS1002: ; expected\n");
        await Seen(bed, view, log);
        var page = view.Page;
        // Letters of one width stay in their columns after an emoji too, which takes two of them.
        async Task<string> Pick(int row, int from, int to)
        {
            const double letter = 7.2, left = 58;
            await bed.Rest(600);
            await bed.Drag(page, new(left + from * letter + 1, row * LogPage.Line + 9), new(left + to * letter + 1, row * LogPage.Line + 9));
            await bed.Press(PhysicalKey.C, Bed.Ctrl);
            await bed.Until(() => bed.Window.Message.StartsWith("Copied"), "the copy");
            return bed.Clipboard!;
        }
        // The emoji of Windows are wider than two letters, and take three.
        var emoji = OperatingSystem.IsWindows() ? 3 : 2;
        Assert.Equal("Build", await Pick(0, 14 + emoji, 19 + emoji));
        Assert.Equal("🔨 B", await Pick(0, 13, 15 + emoji));
        Assert.Equal("b", await Pick(1, 8, 9));
        // A long line goes on beside the window, and can be reached.
        Assert.True(page.MostX > 0);
        await bed.Click(page, 200, 45);
        await bed.Press(PhysicalKey.ArrowRight, times: 3);
        Assert.True(page.X > 0);
        await bed.Press(PhysicalKey.F, Bed.Ctrl);
        await bed.Type("expected");
        await bed.Until(() => !view.Finding, "the match");
        Assert.Equal(2, page.Current);
        await bed.Shot("log-long-line");
    }, (900, 600));

    [Fact]
    public Task Lines_are_selected_and_copied_with_the_mouse_and_the_keyboard() => Run(async (bed, view, log) =>
    {
        Many(log, 0, 5000);
        await Seen(bed, view, log);
        await bed.Press(PhysicalKey.C, Bed.Ctrl);
        view.Page.Focus();
        await bed.Press(PhysicalKey.Home);
        await bed.Press(PhysicalKey.C, Bed.Ctrl);
        Assert.Equal("Select lines to copy first", bed.Window.Message);
        await bed.Press(PhysicalKey.ArrowDown, Bed.Shift, 3);
        await bed.Press(PhysicalKey.C, Bed.Ctrl);
        await bed.Until(() => bed.Window.Message == "Copied 3 lines", "the copy");
        Assert.Equal("info: line 0\ninfo: line 1\ninfo: line 2", bed.Clipboard);
        await bed.Press(PhysicalKey.A, Bed.Ctrl);
        await bed.Press(PhysicalKey.C, Bed.Ctrl);
        await bed.Until(() => bed.Window.Message == $"Copied {5000:N0} lines", "all of it");
        Assert.Equal(5000, bed.Clipboard!.Split('\n').Length);
        await bed.Press(PhysicalKey.Escape);
        Assert.False(view.Page.HasSelection);
        // A click on what looks like a link only puts the cursor there.
        Write(log, "[web] https://evil.example.com/ <a href='x'>\n");
        await Seen(bed, view, log);
        await bed.Press(PhysicalKey.End);
        await bed.Rest(600);
        await bed.Click(view.Page, 90, view.Page.Bounds.Height - 9);
        Assert.Equal($"Copied {5000:N0} lines", bed.Window.Message);
        Assert.Contains("https://evil.example.com/ <a href='x'>", view.Page.Shown);
    });

    [Fact]
    public Task Nothing_is_drawn_while_the_place_is_hidden() => Run(async (bed, view, log) =>
    {
        await bed.Press(PhysicalKey.Digit1, Bed.Alt);
        await bed.Settle();
        var drawn = view.Page.Draws;
        for (var i = 0; i < 10; i++) { Many(log, i * 100, 100); await bed.Rest(30); }
        Assert.Equal(drawn, view.Page.Draws);
        await bed.Press(PhysicalKey.P, Bed.Alt);
        await Seen(bed, view, log);
        Assert.Contains("info: line 999", view.Page.Shown);
        Assert.True(view.Page.Draws > drawn);
        // And while it is seen, many writes make few pictures.
        drawn = view.Page.Draws;
        for (var i = 0; i < 2000; i++) { Many(log, 1000 + i, 1); }
        await Seen(bed, view, log);
        Assert.InRange(view.Page.Draws - drawn, 1, 12);
    });
}
