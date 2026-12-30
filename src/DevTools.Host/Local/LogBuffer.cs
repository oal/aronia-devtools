using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>The latest lines of a process's output, in a fixed amount of memory. Public, as <see cref="Answers"/> is, so that the demo fills the same log.</summary>
public sealed class LogBuffer : ILog
{
    /// <summary>A line of <c>aronia dev</c> itself was completed. Never raised for a line with a source, nor for <see cref="Say"/>.</summary>
    public event Action<string>? Own { add { } remove { } }

    public event Action? Changed { add { } remove { } }

    public long First => 0;
    public long End => 0;

    /// <summary>Raw bytes as they came from the process. Any cut is allowed, in the middle of a character too. One writer at a time.</summary>
    public void Write(ReadOnlySpan<byte> bytes) => throw NotYet();

    /// <summary>A line of the window's own ("Started again at 14:05"), with no source.</summary>
    public void Say(string line) => throw NotYet();

    public int Read(long from, Span<LogLine> into) => 0;
    public long? Find(string? text, LogTone atLeast, long from, bool up, CancellationToken ct) => null;

    private static DevToolsException NotYet() => new(Failure.Unexpected, "The log isn't there yet.");
}
