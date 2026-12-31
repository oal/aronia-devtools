#pragma warning disable xUnit1051
using System.Diagnostics;
using System.Text;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class LogBufferTests
{
    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    internal static LogLine[] Snapshot(LogBuffer log)
    {
        var lines = new List<LogLine>();
        var batch = new LogLine[256];
        long from = 0;
        while (true)
        {
            var count = log.Read(from, batch);
            if (count == 0)
            {
                break;
            }
            for (var i = 0; i < count; i++)
            {
                lines.Add(batch[i]);
            }
            from = batch[count - 1].Number + 1;
        }
        return [.. lines];
    }

    private static void AssertSameAtEveryCut(string input)
    {
        var bytes = Encoding.UTF8.GetBytes(input);
        var whole = new LogBuffer();
        whole.Write(bytes);
        var expected = Snapshot(whole);
        for (var cut = 0; cut <= bytes.Length; cut++)
        {
            var log = new LogBuffer();
            log.Write(bytes.AsSpan(0, cut));
            log.Write(bytes.AsSpan(cut));
            var actual = Snapshot(log);
            Assert.Equal(expected.Length, actual.Length);
            for (var i = 0; i < expected.Length; i++)
            {
                Assert.Equal(expected[i], actual[i]);
            }
        }
    }

    private static void AssertByteByByte(string input)
    {
        var bytes = Encoding.UTF8.GetBytes(input);
        var whole = new LogBuffer();
        whole.Write(bytes);
        var expected = Snapshot(whole);
        var split = new LogBuffer();
        foreach (var b in bytes)
        {
            split.Write([b]);
        }
        Assert.Equal(expected, Snapshot(split));
    }

    [Fact]
    public void LinesEndWithLfCrLfOrCrAndTheLastLineIsShownAndReplaced()
    {
        var log = new LogBuffer();
        log.Write("one\ntwo\r\nthree\rfour"u8);

        Assert.Equal(4, log.End);
        Assert.Equal(["one", "two", "three", "four"], Snapshot(log).Select(l => l.Text));

        log.Write(" more"u8);
        Assert.Equal(4, log.End);
        Assert.Equal("four more", Snapshot(log)[3].Text);

        log.Write("\nfive"u8);
        Assert.Equal(5, log.End);
        Assert.Equal(["one", "two", "three", "four more", "five"], Snapshot(log).Select(l => l.Text));
        Assert.Equal([0L, 1L, 2L, 3L, 4L], Snapshot(log).Select(l => l.Number));
    }

    [Fact]
    public void ALineEndingCanBeSplitBetweenWrites()
    {
        var log = new LogBuffer();
        log.Write("a\r"u8);
        Assert.Equal(["a"], Snapshot(log).Select(l => l.Text));
        log.Write("\nb"u8);
        Assert.Equal(["a", "b"], Snapshot(log).Select(l => l.Text));
        log.Write("\r"u8);
        log.Write("\n"u8);
        Assert.Equal(["a", "b"], Snapshot(log).Select(l => l.Text));
    }

    [Fact]
    public void EmptyLinesAreKept()
    {
        var log = new LogBuffer();
        log.Write("\n\nx\n"u8);
        var lines = Snapshot(log);
        Assert.Equal(["", "", "x"], lines.Select(l => l.Text));
        Assert.Equal([0L, 1L, 2L], lines.Select(l => l.Number));
    }

    [Fact]
    public void SourceIsOnlyHostOrWebAtTheStartOfALine()
    {
        var log = new LogBuffer();
        log.Write("""
            [host] Host: ready
            [web] Vite ready
            [host]x y
            [other] z
            [host]  spaced
            host without brackets
            [web]
            """u8);
        log.Write("\n"u8);

        var lines = Snapshot(log);
        Assert.Equal(
            ["host", "web", null, null, "host", null, null],
            lines.Select(l => l.Source));
        Assert.Equal(
            ["Host: ready", "Vite ready", "[host]x y", "[other] z", " spaced", "host without brackets", "[web]"],
            lines.Select(l => l.Text));
    }

    [Fact]
    public void APartialLineShowsItsSourceWithoutThePrefix()
    {
        var log = new LogBuffer();
        log.Write("[host] Host: ready"u8);

        var line = Assert.Single(Snapshot(log));
        Assert.Equal("host", line.Source);
        Assert.Equal("Host: ready", line.Text);
        Assert.False(line.Cut);

        log.Write(" and more"u8);
        line = Assert.Single(Snapshot(log));
        Assert.Equal("Host: ready and more", line.Text);

        var web = new LogBuffer();
        web.Write("[web] "u8);
        var webLine = Assert.Single(Snapshot(web));
        Assert.Equal("web", webLine.Source);
        Assert.Equal("", webLine.Text);
        Assert.Equal(1, web.End);
    }

    [Fact]
    public void OwnIsRaisedForCompleteDevLinesOnly()
    {
        var log = new LogBuffer();
        var own = new List<string>();
        log.Own += line => own.Add(line);

        log.Write("[host] Host: ready\n"u8);
        Assert.Empty(own);

        log.Write("partial"u8);
        Assert.Empty(own);

        log.Write(" rest\n"u8);
        Assert.Equal(["partial rest"], own);

        log.Write("  indented\n"u8);
        Assert.Equal(["partial rest", "  indented"], own);

        log.Say("said by the window");
        Assert.Equal(["partial rest", "  indented"], own);

        log.Write("[web] [host] Host: ready\n"u8);
        Assert.Equal(["partial rest", "  indented"], own);
    }

    [Fact]
    public void ToneFollowsTheSourceAndIndentedLinesKeepIt()
    {
        var log = new LogBuffer();
        log.Write("""
            warn: plain warning
            warn: another
            fail: failed
            crit: critical
            error: error prefix
            Something: error in the middle
            Something: warning in the middle
            [host] warn: host warning
            [host] fail: host failure
            [web] error: web error
            [web] Something: warning from web
            plain line
              indented after plain
            error: an error
              detail one
            	detail two
            warn: a warning
              detail three
            [host] crit: host critical
            [host]   host detail
            """u8);
        log.Write("\n"u8);

        var lines = Snapshot(log);
        var expected = new LogTone[]
        {
            LogTone.Warning, LogTone.Warning, LogTone.Error, LogTone.Error, LogTone.Error, LogTone.Error, LogTone.Warning,
            LogTone.Warning, LogTone.Error, LogTone.Error, LogTone.Warning,
            LogTone.Plain, LogTone.Plain,
            LogTone.Error, LogTone.Error, LogTone.Error,
            LogTone.Warning, LogTone.Warning,
            LogTone.Error, LogTone.Error,
        };
        Assert.Equal(expected, lines.Select(l => l.Tone));
    }

    [Fact]
    public void EscapeSequencesAreRemovedIncludingAcrossWrites()
    {
        const string input = "before \u001b[31mred\u001b[0m after\n"
            + "\u001b]0;a title\u0007visible\n"
            + "\u001b]0;another title\u001b\\visible too\n"
            + "\u001b(Bplain\n"
            + "\u001b[1;31;40mmore\u001b[00m\n";
        var log = new LogBuffer();
        log.Write(Bytes(input));

        var lines = Snapshot(log);
        Assert.Equal(["before red after", "visible", "visible too", "plain", "more"], lines.Select(l => l.Text));

        AssertSameAtEveryCut(input);
        AssertByteByByte(input);
    }

    [Fact]
    public void ControlCharactersAndDirectionControlsAreWrittenOut()
    {
        var log = new LogBuffer();
        log.Write(Bytes("a\tb\u0007c\u202ed\u2066e\u0085f\u007fg\n"));

        var line = Snapshot(log)[0];
        Assert.Equal("a\tb\\u0007c\\u202ed\\u2066e\\u0085f\\u007fg", line.Text);
    }

    [Fact]
    public void InvalidUtf8BecomesTheReplacementCharacter()
    {
        var log = new LogBuffer();
        log.Write([(byte)'a', 0xFF, (byte)'b', 0xC3, (byte)'x', (byte)'\n']);

        Assert.Equal("a\uFFFDb\uFFFDx", Snapshot(log)[0].Text);
    }

    [Fact]
    public void ValidUtf8IsKeptAtEveryCut()
    {
        const string input = "héllo 😀 world\n";
        var log = new LogBuffer();
        log.Write(Bytes(input));

        Assert.Equal(["héllo 😀 world"], Snapshot(log).Select(l => l.Text));
        AssertSameAtEveryCut(input);
        AssertByteByByte(input);
    }

    [Theory]
    [InlineData("aru_abc123 card", "aru_(hidden) card")]
    [InlineData("arc_A-b_c+d/e=f tail", "arc_(hidden) tail")]
    [InlineData("whsec_YWJjZA== tail", "whsec_(hidden) tail")]
    [InlineData("prefix aru_abc, next arc_def. whsec_ghi", "prefix aru_(hidden), next arc_(hidden). whsec_(hidden)")]
    [InlineData("aru_ tail", "aru_ tail")]
    [InlineData("ARU_abc", "ARU_abc")]
    [InlineData("not aru_but-with-dash end", "not aru_(hidden) end")]
    [InlineData("aru_abc-def_ghi+jkl/mno=pqr rest", "aru_(hidden) rest")]
    [InlineData("aru_(hidden) stays", "aru_(hidden) stays")]
    [InlineData("aru_ followed by a non-token: x", "aru_ followed by a non-token: x")]
    public void SecretsAreHidden(string input, string expected)
    {
        var log = new LogBuffer();
        log.Write(Bytes(input + "\n"));

        Assert.Equal(expected, Snapshot(log)[0].Text);
        AssertSameAtEveryCut(input + "\n");
    }

    [Theory]
    [InlineData("aru_abc\u001b[31mdef tail", "aru_(hidden) tail")]
    [InlineData("aru_\u001b[0mabc tail", "aru_(hidden) tail")]
    [InlineData("ar\u001b[1mu_abc tail", "aru_(hidden) tail")]
    public void AColourInsideASecretHidesItStill(string input, string expected)
    {
        var log = new LogBuffer();
        log.Write(Bytes(input + "\n"));

        Assert.Equal(expected, Snapshot(log)[0].Text);
        AssertSameAtEveryCut(input + "\n");
    }

    [Fact]
    public void AnIndentedLineHasTheToneOfItsOwnProcess()
    {
        var log = new LogBuffer();
        log.Write("[host] fail: broken\n[web] ready\n[host]       at Example.Run()\n[web]   more\n"u8);

        Assert.Equal([LogTone.Error, LogTone.Plain, LogTone.Error, LogTone.Plain], Snapshot(log).Select(l => l.Tone));
    }

    [Fact]
    public void ASecretPrefixAtTheEndOfALineIsKept()
    {
        var log = new LogBuffer();
        log.Write("aru_\narc_\nwhsec_\n"u8);

        Assert.Equal(["aru_", "arc_", "whsec_"], Snapshot(log).Select(l => l.Text));
        AssertSameAtEveryCut("aru_\narc_\nwhsec_\n");
    }

    [Fact]
    public void LinesAreCutAtFourThousandCharacters()
    {
        var log = new LogBuffer();
        log.Write(Bytes(new string('a', 4000) + "\n" + new string('b', 4001) + "\n"));
        log.Write(Bytes("[host] " + new string('c', 4001) + "\n"));

        var lines = Snapshot(log);
        Assert.Equal(4000, lines[0].Text.Length);
        Assert.False(lines[0].Cut);
        Assert.Equal(4000, lines[1].Text.Length);
        Assert.True(lines[1].Cut);
        Assert.Equal("host", lines[2].Source);
        Assert.Equal(4000, lines[2].Text.Length);
        Assert.True(lines[2].Cut);
    }

    [Fact]
    public void ALongLineWithoutAnEndUsesNoMoreThanFourThousandCharacters()
    {
        var log = new LogBuffer();
        log.Write(Bytes(new string('a', 100_000)));
        var lines = Snapshot(log);
        Assert.Single(lines);
        Assert.Equal(4000, lines[0].Text.Length);
        Assert.True(lines[0].Cut);
        Assert.Equal(1, log.End);

        log.Write("b"u8);
        Assert.Equal(4000, Snapshot(log)[0].Text.Length);
        Assert.True(Snapshot(log)[0].Cut);
    }

    [Fact]
    public void EscapesAreCutWhole()
    {
        var log = new LogBuffer();
        log.Write(Bytes(new string('\u0007', 1000)));
        var line = Snapshot(log)[0];
        Assert.True(line.Cut);
        Assert.True(line.Text.Length <= 4000);
        Assert.Equal(0, line.Text.Length % 6);
    }

    [Fact]
    public void TheLatestFiftyThousandLinesAreKept()
    {
        var log = new LogBuffer();
        var buffer = new byte[32];
        for (var i = 0; i < 50_000; i++)
        {
            var length = Encoding.UTF8.GetBytes($"{i}\n", buffer);
            log.Write(buffer.AsSpan(0, length));
        }
        Assert.Equal(0, log.First);
        Assert.Equal(50_000, log.End);

        var length2 = Encoding.UTF8.GetBytes("50000\n", buffer);
        log.Write(buffer.AsSpan(0, length2));

        Assert.Equal(1, log.First);
        Assert.Equal(50_001, log.End);
        var lines = Snapshot(log);
        Assert.Equal(50_000, lines.Length);
        Assert.Equal(1, lines[0].Number);
        Assert.Equal("1", lines[0].Text);
        Assert.Equal(50_000, lines[^1].Number);
        Assert.Equal("50000", lines[^1].Text);
    }

    [Fact]
    public void TheLatestEightMegabytesOfTextAreKept()
    {
        const int lineLength = 500;
        const int lineCount = 20_000;
        var log = new LogBuffer();
        var text = new string('x', lineLength);
        for (var i = 0; i < lineCount; i++)
        {
            var line = $"{i:D6} " + text[..(lineLength - 7)] + "\n";
            log.Write(Bytes(line));
        }

        Assert.True(log.First > 0);
        Assert.Equal(lineCount, log.End);
        var lines = Snapshot(log);
        Assert.Equal(log.First, lines[0].Number);
        Assert.Equal(lineCount - 1, lines[^1].Number);
        Assert.Equal(lineLength, lines[^1].Text.Length);
        Assert.Equal((long)(lineCount - log.First) * lineLength, lines.Sum(l => (long)Encoding.UTF8.GetByteCount(l.Text)));
        Assert.True(Encoding.UTF8.GetByteCount(string.Concat(lines.Select(l => l.Text))) <= 8 * 1024 * 1024);
    }

    [Fact]
    public void ReadStartsWhereAskedAndSkipsDroppedLines()
    {
        var log = new LogBuffer();
        for (var i = 0; i < 10; i++)
        {
            log.Write(Bytes($"line {i}\n"));
        }
        var batch = new LogLine[3];
        Assert.Equal(3, log.Read(5, batch));
        Assert.Equal([5L, 6L, 7L], batch.Select(l => l.Number));
        Assert.Equal(0, log.Read(100, batch));
        Assert.Equal(0, log.Read(0, Span<LogLine>.Empty));

        for (var i = 10; i < 50_010; i++)
        {
            log.Write(Bytes($"line {i}\n"));
        }
        Assert.Equal(10, log.First);
        var fromStart = new LogLine[10];
        Assert.Equal(10, log.Read(0, fromStart));
        Assert.Equal(10, fromStart[0].Number);
        Assert.Equal("line 10", fromStart[0].Text);
    }

    [Fact]
    public void FindLooksWithoutCaseUpAndDownAcrossTheLimit()
    {
        var log = new LogBuffer();
        for (var i = 0; i < 60_000; i++)
        {
            var text = i switch
            {
                9_999 => "needle DROPPED",
                10_050 => "Needle early",
                55_000 => "needle late",
                40_000 => "error: need attention",
                _ => $"line {i}",
            };
            log.Write(Bytes(text + "\n"));
        }
        Assert.Equal(10_000, log.First);

        Assert.Equal(55_000, log.Find("needle", LogTone.Plain, 60_000, up: true, CancellationToken.None));
        Assert.Equal(10_050, log.Find("NEEDLE", LogTone.Plain, 55_000 - 1, up: true, CancellationToken.None));
        Assert.Equal(55_000, log.Find("needle", LogTone.Plain, 50_000, up: false, CancellationToken.None));
        Assert.Equal(55_000, log.Find("needle", LogTone.Plain, 54_999, up: false, CancellationToken.None));
        Assert.Equal(10_050, log.Find("needle", LogTone.Plain, 0, up: false, CancellationToken.None));
        Assert.Null(log.Find("needle", LogTone.Warning, 0, up: false, CancellationToken.None));
        Assert.Equal(40_000, log.Find(null, LogTone.Error, 0, up: false, CancellationToken.None));
        Assert.Equal(40_000, log.Find(null, LogTone.Error, 60_000, up: true, CancellationToken.None));
        Assert.Null(log.Find("absent", LogTone.Plain, 0, up: false, CancellationToken.None));
        Assert.Null(log.Find("absent", LogTone.Plain, 60_000, up: true, CancellationToken.None));
        Assert.Equal(55_000, log.Find("needle", LogTone.Plain, 999_999, up: true, CancellationToken.None));
        Assert.Null(log.Find("needle", LogTone.Plain, 60_000, up: false, CancellationToken.None));
    }

    [Fact]
    public void FindCanBeCancelled()
    {
        var log = new LogBuffer();
        log.Write(Bytes("needle\n"));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => log.Find("needle", LogTone.Plain, 0, up: false, cancelled.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => log.Find("needle", LogTone.Plain, 0, up: true, cancelled.Token));
    }

    [Fact]
    public async Task ChangedIsRaisedAtMostTenTimesASecondAndOnceAfterTheLastWrite()
    {
        var log = new LogBuffer();
        var raised = 0;
        var recording = 0;
        var times = new List<long>();
        var clock = Stopwatch.StartNew();
        log.Changed += () =>
        {
            Interlocked.Increment(ref raised);
            if (Volatile.Read(ref recording) == 1)
            {
                lock (times)
                {
                    times.Add(clock.ElapsedMilliseconds);
                }
            }
        };

        log.Write("one\n"u8);
        log.Write("two\n"u8);
        log.Write("three\n"u8);
        await Task.Delay(250);
        Assert.Equal(1, raised);

        log.Write("four\n"u8);
        await Task.Delay(250);
        Assert.Equal(2, raised);

        Volatile.Write(ref recording, 1);
        lock (times)
        {
            times.Clear();
        }
        var lastWrite = 0L;
        var until = Stopwatch.StartNew();
        while (until.ElapsedMilliseconds < 1050)
        {
            log.Write("many\n"u8);
            lastWrite = clock.ElapsedMilliseconds;
            await Task.Delay(2);
        }
        await Task.Delay(200);
        Volatile.Write(ref recording, 0);

        List<long> recorded;
        lock (times)
        {
            recorded = [.. times];
        }
        Assert.NotEmpty(recorded);
        Assert.True(recorded.Count <= 13, $"Raised {recorded.Count} times in about a second.");
        // The clock that spaces them moves 16 ms at a time on Windows.
        for (var i = 1; i < recorded.Count; i++)
        {
            Assert.True(recorded[i] - recorded[i - 1] >= 80, $"Two changes were {recorded[i] - recorded[i - 1]} ms apart.");
        }
        Assert.True(recorded[^1] >= lastWrite, "The last write has no change after it.");
        var after = raised;
        await Task.Delay(300);
        Assert.Equal(after, raised);
    }

    [Fact]
    public void SayAddsALineWithNoSourceAndRaisesNoOwn()
    {
        var log = new LogBuffer();
        var own = 0;
        log.Own += _ => own++;

        log.Say("Started again at 14:05");
        log.Say("warn: be careful");
        log.Say(new string('a', 4001));

        var lines = Snapshot(log);
        Assert.Equal(3, lines.Length);
        Assert.All(lines, l => Assert.Null(l.Source));
        Assert.Equal("Started again at 14:05", lines[0].Text);
        Assert.Equal(LogTone.Plain, lines[0].Tone);
        Assert.Equal(LogTone.Warning, lines[1].Tone);
        Assert.Equal(4000, lines[2].Text.Length);
        Assert.True(lines[2].Cut);
        Assert.Equal(0, own);
    }

    [Fact]
    public async Task SeveralReadersSeeWholeLinesWhileOneWrites()
    {
        var log = new LogBuffer();
        var written = 20_000;
        static string Expected(int number) => $"{number:D6} " + new string((char)('a' + number % 26), 113);
        var stop = false;
        var errors = 0;
        var readers = new List<Task>();
        for (var r = 0; r < 3; r++)
        {
            var seed = r;
            readers.Add(Task.Run(() =>
            {
                var batch = new LogLine[64];
                long from = seed * 100;
                while (!Volatile.Read(ref stop))
                {
                    var count = log.Read(from, batch);
                    for (var i = 0; i < count; i++)
                    {
                        var line = batch[i];
                        if (line.Number < 0 || line.Number >= written || line.Text != Expected((int)line.Number))
                        {
                            Interlocked.Increment(ref errors);
                        }
                    }
                    if (count > 0)
                    {
                        from = batch[count - 1].Number + 1;
                    }
                    else
                    {
                        from = Math.Max(0, log.End - 500);
                    }
                }
            }));
        }
        var writing = Task.Run(() =>
        {
            for (var i = 0; i < written; i++)
            {
                log.Write(Bytes(Expected(i) + "\n"));
            }
        });
        await writing;
        Volatile.Write(ref stop, true);
        await Task.WhenAll(readers);

        Assert.Equal(0, errors);
        Assert.Equal(written, log.End);
        var tail = Snapshot(log);
        Assert.Equal(written, tail.Length);
        Assert.Equal(Expected(written - 1), tail[^1].Text);
        Assert.Equal(Expected(0), tail[0].Text);
    }
}

/// <summary>Runs alone, since the memory it reads is the whole process's.</summary>
[CollectionDefinition(nameof(LogBufferCost), DisableParallelization = true)]
[Collection(nameof(LogBufferCost))]
public class LogBufferCost
{
    [Fact]
    public void AMillionLinesStayUnderTwoSecondsAndTenMegabytes()
    {
        const int lines = 1_000_000;
        var chunk = new byte[1000 * 121];
        var text = Encoding.ASCII.GetBytes(new string('x', 120) + "\n");
        for (var i = 0; i < 1000; i++)
        {
            text.CopyTo(chunk.AsSpan(i * 121, 121));
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var before = GC.GetTotalMemory(true);
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var log = new LogBuffer();
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 1000; i++)
        {
            log.Write(chunk);
        }
        watch.Stop();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        var kept = GC.GetTotalMemory(true) - before;

        Assert.Equal(lines, log.End);
        Assert.True(log.First > 0);
        // A busy machine may make one run slow, so the best of three counts.
        var best = watch.Elapsed;
        for (var again = 0; again < 2 && best >= TimeSpan.FromSeconds(2); again++)
        {
            var other = new LogBuffer();
            watch.Restart();
            for (var i = 0; i < 1000; i++)
            {
                other.Write(chunk);
            }
            best = watch.Elapsed < best ? watch.Elapsed : best;
        }
        Assert.True(best < TimeSpan.FromSeconds(2), $"A million lines took {best.TotalMilliseconds:0} ms.");
        Assert.True(kept < 10 * 1024 * 1024, $"Kept {kept} bytes.");
        Assert.True(allocated < 10 * 1024 * 1024, $"Allocated {allocated} bytes.");
        var tail = LogBufferTests.Snapshot(log);
        Assert.Equal(120, tail[^1].Text.Length);
        Assert.Equal(lines - log.First, tail.Length);
    }
}
