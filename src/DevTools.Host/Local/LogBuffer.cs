using System.Text;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>The latest lines of a process's output, in a fixed amount of memory. Public, as <see cref="Answers"/> is, so that the demo fills the same log.</summary>
public sealed class LogBuffer : ILog
{
    private const int MaxLines = 50_000;
    private const int ChunkSize = 256 * 1024;
    private const int MaxChunks = 32;
    private const int MaxBytes = ChunkSize * MaxChunks;
    private const int MaxChars = 4_000;
    private const int MaxSourcePrefix = 7;
    private const int MaxLineBytes = (MaxChars + MaxSourcePrefix) * 6;
    private const int ChangeIntervalMs = 100;
    private const int SearchBatch = 128;

    private const byte SourceNone = 0;
    private const byte SourceHost = 1;
    private const byte SourceWeb = 2;
    private const byte CutBit = 1 << 4;

    private const int SecretNone = 0;
    private const int SecretA = 1;
    private const int SecretAr = 2;
    private const int SecretAru = 3;
    private const int SecretArc = 4;
    private const int SecretW = 5;
    private const int SecretWh = 6;
    private const int SecretWhs = 7;
    private const int SecretWhse = 8;
    private const int SecretWhsec = 9;
    private const int SecretPrefixSeen = 10;
    private const int SecretToken = 11;

    private struct Meta
    {
        public int Offset;
        public ushort Length;
        public byte Flags;
    }

    private readonly Lock _gate = new();
    private readonly Lock _writeGate = new();
    private readonly Lock _changeGate = new();
    private readonly Meta[] _meta = new Meta[MaxLines];
    private readonly byte[][] _chunks = new byte[MaxChunks][];
    private int _head;
    private int _count;
    private long _first;
    private int _tail;
    private long _usedBytes;

    // One writer only: the line being built, and what reading it needs.
    private readonly byte[] _line = new byte[MaxLineBytes];
    private readonly byte[] _partial = new byte[MaxLineBytes];
    private int _lineLength;
    private int _lineUnits;
    private bool _cut;
    private int _sourcePrefix = -1;
    private int _escapeState;
    private int _secretState;
    private bool _afterCr;
    private bool _sayPhase;
    // By source, since the lines of two processes come between each other.
    private readonly LogTone[] _lastTone = new LogTone[3];
    private readonly Decoder _utf8 = new UTF8Encoding(false, false).GetDecoder();

    // What readers see of the unfinished last line, under _gate.
    private bool _partialPresent;
    private int _partialLength;
    private byte _partialFlags;

    private Timer? _timer;
    private bool _timerArmed;
    private bool _changedPending;
    private long _lastEventTicks;

    /// <summary>A line of <c>aronia dev</c> itself was completed. Never raised for a line with a source, nor for <see cref="Say"/>.</summary>
    public event Action<string>? Own;

    public event Action? Changed;

    public long First
    {
        get
        {
            lock (_gate)
            {
                return _first;
            }
        }
    }

    public long End
    {
        get
        {
            lock (_gate)
            {
                return _first + _count + (_partialPresent ? 1 : 0);
            }
        }
    }

    /// <summary>Raw bytes as they came from the process. Any cut is allowed, in the middle of a character too. One writer at a time.</summary>
    public void Write(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return;
        }
        List<string>? own = null;
        bool changed;
        lock (_writeGate)
        {
            changed = ProcessBytes(bytes, ref own);
            if (changed)
            {
                PublishPartial();
            }
        }
        if (own is not null && Own is { } handler)
        {
            foreach (var line in own)
            {
                handler(line);
            }
        }
        if (changed)
        {
            NoteChanged();
        }
    }

    /// <summary>A line of the window's own ("Started again at 14:05"), with no source.</summary>
    public void Say(string line)
    {
        line ??= "";
        List<string>? own = null;
        bool changed;
        lock (_writeGate)
        {
            changed = false;
            if (_lineLength > 0)
            {
                EndLine(ref changed, ref own);
            }
            ResetLine();
            _sayPhase = true;
            for (var i = 0; i < line.Length; i++)
            {
                var c = line[i];
                if (char.IsHighSurrogate(c) && i + 1 < line.Length && char.IsLowSurrogate(line[i + 1]))
                {
                    ProcessRune(char.ConvertToUtf32(c, line[i + 1]), ref changed, ref own);
                    i++;
                }
                else if (char.IsSurrogate(c))
                {
                    ProcessRune(0xFFFD, ref changed, ref own);
                }
                else if (c is '\r' or '\n')
                {
                    ProcessRune(' ', ref changed, ref own);
                }
                else
                {
                    ProcessRune(c, ref changed, ref own);
                }
            }
            EndLine(ref changed, ref own);
            _sayPhase = false;
            if (changed)
            {
                PublishPartial();
            }
        }
        if (own is not null && Own is { } handler)
        {
            foreach (var text in own)
            {
                handler(text);
            }
        }
        if (changed)
        {
            NoteChanged();
        }
    }

    public int Read(long from, Span<LogLine> into)
    {
        if (into.IsEmpty)
        {
            return 0;
        }
        Span<byte> scratch = stackalloc byte[MaxLineBytes];
        var filled = 0;
        var number = from;
        while (filled < into.Length)
        {
            int length;
            byte flags;
            lock (_gate)
            {
                if (number < _first)
                {
                    number = _first;
                }
                var index = number - _first;
                if (index < _count)
                {
                    var meta = _meta[(_head + (int)index) % MaxLines];
                    length = meta.Length;
                    flags = meta.Flags;
                    if (length > 0)
                    {
                        ReadRing(meta.Offset, length, scratch);
                    }
                }
                else if (index == _count && _partialPresent)
                {
                    length = _partialLength;
                    flags = _partialFlags;
                    if (length > 0)
                    {
                        _partial.AsSpan(0, length).CopyTo(scratch);
                    }
                }
                else
                {
                    break;
                }
            }
            var text = length == 0 ? "" : Encoding.UTF8.GetString(scratch[..length]);
            into[filled++] = new LogLine(number, SourceName((byte)(flags & 3)), (LogTone)((flags >> 2) & 3), text, (flags & CutBit) != 0);
            number++;
        }
        return filled;
    }

    public long? Find(string? text, LogTone atLeast, long from, bool up, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var batch = new LogLine[SearchBatch];
        if (up)
        {
            var number = from;
            var end = End;
            if (end == 0)
            {
                return null;
            }
            if (number >= end)
            {
                number = end - 1;
            }
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var first = First;
                if (number < first)
                {
                    return null;
                }
                var start = Math.Max(first, number - (SearchBatch - 1));
                var count = Read(start, batch);
                if (count == 0)
                {
                    return null;
                }
                var next = number;
                for (var i = count - 1; i >= 0; i--)
                {
                    if ((i & 31) == 0)
                    {
                        ct.ThrowIfCancellationRequested();
                    }
                    var line = batch[i];
                    if (line.Number > next)
                    {
                        continue;
                    }
                    if (Matches(line, text, atLeast))
                    {
                        return line.Number;
                    }
                    next = line.Number - 1;
                }
                number = Math.Min(next, start - 1);
                if (number < First)
                {
                    return null;
                }
            }
        }
        else
        {
            var number = from;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var first = First;
                var end = End;
                if (number < first)
                {
                    number = first;
                }
                if (number >= end)
                {
                    return null;
                }
                var count = Read(number, batch);
                if (count == 0)
                {
                    return null;
                }
                var next = number;
                for (var i = 0; i < count; i++)
                {
                    if ((i & 31) == 0)
                    {
                        ct.ThrowIfCancellationRequested();
                    }
                    var line = batch[i];
                    if (line.Number < next)
                    {
                        continue;
                    }
                    if (Matches(line, text, atLeast))
                    {
                        return line.Number;
                    }
                    next = line.Number + 1;
                }
                number = Math.Max(next, number + 1);
                if (number < First)
                {
                    number = First;
                }
                if (number >= End)
                {
                    return null;
                }
            }
        }
    }

    private static bool Matches(LogLine line, string? text, LogTone atLeast) =>
        line.Tone >= atLeast && (string.IsNullOrEmpty(text) || line.Text.Contains(text, StringComparison.OrdinalIgnoreCase));

    private static string? SourceName(byte source) => source == SourceHost ? "host" : source == SourceWeb ? "web" : null;

    private static byte Flags(byte source, LogTone tone, bool cut) =>
        (byte)(source | ((int)tone << 2) | (cut ? CutBit : 0));

    private bool ProcessBytes(ReadOnlySpan<byte> bytes, ref List<string>? own)
    {
        var changed = false;
        Span<char> chars = stackalloc char[4096];
        var offset = 0;
        while (offset < bytes.Length)
        {
            _utf8.Convert(bytes[offset..], chars, false, out var bytesUsed, out var charsUsed, out _);
            if (bytesUsed == 0 && charsUsed == 0)
            {
                break;
            }
            offset += bytesUsed;
            var i = 0;
            while (i < charsUsed)
            {
                // Most of a log is ordinary ASCII: take a run of it at a time.
                if (_escapeState == 0 && _secretState == SecretNone && !_afterCr && _sourcePrefix != -1)
                {
                    var first = chars[i];
                    if (first >= 0x20 && first <= 0x7E && first != 'a' && first != 'w')
                    {
                        var allowed = AllowedUnits;
                        var start = i;
                        while (i < charsUsed)
                        {
                            var cc = chars[i];
                            if (cc < 0x20 || cc > 0x7E || cc == 'a' || cc == 'w')
                            {
                                break;
                            }
                            if (_lineUnits < allowed)
                            {
                                _line[_lineLength++] = (byte)cc;
                                _lineUnits++;
                                changed = true;
                            }
                            else if (!_cut)
                            {
                                _cut = true;
                                changed = true;
                            }
                            i++;
                        }
                        if (i > start)
                        {
                            continue;
                        }
                    }
                }
                var c = chars[i];
                if (char.IsHighSurrogate(c) && i + 1 < charsUsed && char.IsLowSurrogate(chars[i + 1]))
                {
                    ProcessRune(char.ConvertToUtf32(c, chars[i + 1]), ref changed, ref own);
                    i += 2;
                }
                else if (char.IsSurrogate(c))
                {
                    ProcessRune(0xFFFD, ref changed, ref own);
                    i++;
                }
                else
                {
                    ProcessRune(c, ref changed, ref own);
                    i++;
                }
            }
        }
        return changed;
    }

    private void ProcessRune(int cp, ref bool changed, ref List<string>? own)
    {
        if (cp == '\r')
        {
            EndLine(ref changed, ref own);
            _afterCr = true;
            return;
        }
        if (cp == '\n')
        {
            if (_afterCr)
            {
                _afterCr = false;
            }
            else
            {
                EndLine(ref changed, ref own);
            }
            return;
        }
        if (_afterCr)
        {
            _afterCr = false;
        }
        if (_escapeState != 0)
        {
            Escape(cp);
            return;
        }
        if (cp == 0x1B)
        {
            // What is known of a token goes on after a colour, since the line is shown without it.
            _escapeState = 1;
            return;
        }
        if (cp <= 0x7F)
        {
            var b = (byte)cp;
            if (_secretState == SecretToken)
            {
                if (IsTokenChar(b))
                {
                    return;
                }
                _secretState = NextSecret(SecretNone, b);
            }
            else if (_secretState == SecretPrefixSeen)
            {
                if (IsTokenChar(b))
                {
                    changed |= AppendLiteral("(hidden)"u8, 8);
                    _secretState = SecretToken;
                    return;
                }
                _secretState = NextSecret(SecretNone, b);
            }
            else
            {
                _secretState = NextSecret(_secretState, b);
            }
            changed |= AppendAscii(b);
            return;
        }
        _secretState = SecretNone;
        changed |= AppendRune(cp);
    }

    private static int NextSecret(int state, byte b) => state switch
    {
        SecretA => b == 'r' ? SecretAr : b == 'a' ? SecretA : b == 'w' ? SecretW : SecretNone,
        SecretAr => b == 'u' ? SecretAru : b == 'c' ? SecretArc : b == 'a' ? SecretA : b == 'w' ? SecretW : SecretNone,
        SecretAru or SecretArc => b == '_' ? SecretPrefixSeen : b == 'a' ? SecretA : b == 'w' ? SecretW : SecretNone,
        SecretW => b == 'h' ? SecretWh : b == 'a' ? SecretA : b == 'w' ? SecretW : SecretNone,
        SecretWh => b == 's' ? SecretWhs : b == 'a' ? SecretA : b == 'w' ? SecretW : SecretNone,
        SecretWhs => b == 'e' ? SecretWhse : b == 'a' ? SecretA : b == 'w' ? SecretW : SecretNone,
        SecretWhse => b == 'c' ? SecretWhsec : b == 'a' ? SecretA : b == 'w' ? SecretW : SecretNone,
        SecretWhsec => b == '_' ? SecretPrefixSeen : b == 'a' ? SecretA : b == 'w' ? SecretW : SecretNone,
        _ => b == 'a' ? SecretA : b == 'w' ? SecretW : SecretNone,
    };

    private static bool IsTokenChar(byte b) =>
        (b >= 'a' && b <= 'z') || (b >= 'A' && b <= 'Z') || (b >= '0' && b <= '9')
        || b is (byte)'_' or (byte)'-' or (byte)'+' or (byte)'/' or (byte)'=';

    private void Escape(int cp)
    {
        switch (_escapeState)
        {
            case 1: // after ESC
                _escapeState = cp switch
                {
                    '[' => 2,
                    ']' or 'P' or 'X' or '^' or '_' => 4,
                    '(' or ')' or '*' or '+' or '-' or '.' or '/' => 6,
                    0x1B => 1,
                    _ => 0,
                };
                break;
            case 2: // CSI
                if (cp >= 0x40 && cp <= 0x7E)
                {
                    _escapeState = 0;
                }
                else if (cp == 0x1B)
                {
                    _escapeState = 1;
                }
                break;
            case 4: // OSC/DCS/PM/APC
                if (cp == 0x07 || cp == 0x9C)
                {
                    _escapeState = 0;
                }
                else if (cp == 0x1B)
                {
                    _escapeState = 5;
                }
                break;
            case 5: // inside a string, after ESC
                if (cp == '\\')
                {
                    _escapeState = 0;
                }
                else if (cp != 0x1B)
                {
                    _escapeState = 4;
                }
                break;
            case 6: // ESC ( and friends: one more byte
                _escapeState = 0;
                break;
        }
    }

    private int AllowedUnits => MaxChars + (_sourcePrefix < 0 ? MaxSourcePrefix : _sourcePrefix);

    private bool AppendAscii(byte b)
    {
        if (b == '\t' || (b >= 0x20 && b <= 0x7E))
        {
            if (_lineUnits + 1 > AllowedUnits)
            {
                return MarkCut();
            }
            _line[_lineLength++] = b;
            _lineUnits++;
            UpdateSourcePrefix();
            return true;
        }
        return AppendEscape(b);
    }

    private bool AppendRune(int cp)
    {
        if (cp <= 0xFFFF && cp != '\t' && (char.IsControl((char)cp)
            || (cp >= 0x202A && cp <= 0x202E)
            || (cp >= 0x2066 && cp <= 0x2069)))
        {
            return AppendEscape(cp);
        }
        var units = cp > 0xFFFF ? 2 : 1;
        if (_lineUnits + units > AllowedUnits)
        {
            return MarkCut();
        }
        if (cp <= 0x7FF)
        {
            _line[_lineLength++] = (byte)(0xC0 | (cp >> 6));
            _line[_lineLength++] = (byte)(0x80 | (cp & 0x3F));
        }
        else if (cp <= 0xFFFF)
        {
            _line[_lineLength++] = (byte)(0xE0 | (cp >> 12));
            _line[_lineLength++] = (byte)(0x80 | ((cp >> 6) & 0x3F));
            _line[_lineLength++] = (byte)(0x80 | (cp & 0x3F));
        }
        else
        {
            _line[_lineLength++] = (byte)(0xF0 | (cp >> 18));
            _line[_lineLength++] = (byte)(0x80 | ((cp >> 12) & 0x3F));
            _line[_lineLength++] = (byte)(0x80 | ((cp >> 6) & 0x3F));
            _line[_lineLength++] = (byte)(0x80 | (cp & 0x3F));
        }
        _lineUnits += units;
        UpdateSourcePrefix();
        return true;
    }

    private bool AppendEscape(int cp)
    {
        if (_lineUnits + 6 > AllowedUnits)
        {
            return MarkCut();
        }
        _line[_lineLength++] = (byte)'\\';
        _line[_lineLength++] = (byte)'u';
        _line[_lineLength++] = Hex((cp >> 12) & 0xF);
        _line[_lineLength++] = Hex((cp >> 8) & 0xF);
        _line[_lineLength++] = Hex((cp >> 4) & 0xF);
        _line[_lineLength++] = Hex(cp & 0xF);
        _lineUnits += 6;
        UpdateSourcePrefix();
        return true;
    }

    private bool AppendLiteral(ReadOnlySpan<byte> text, int units)
    {
        if (_lineUnits + units > AllowedUnits)
        {
            return MarkCut();
        }
        text.CopyTo(_line.AsSpan(_lineLength));
        _lineLength += text.Length;
        _lineUnits += units;
        UpdateSourcePrefix();
        return true;
    }

    private bool MarkCut()
    {
        if (_cut)
        {
            return false;
        }
        _cut = true;
        return true;
    }

    private static byte Hex(int digit) => (byte)(digit < 10 ? '0' + digit : 'a' + digit - 10);

    private void UpdateSourcePrefix()
    {
        if (_sourcePrefix != -1)
        {
            return;
        }
        var span = _line.AsSpan(0, _lineLength);
        if (span.Length >= 7 && span[..7].SequenceEqual("[host] "u8))
        {
            _sourcePrefix = 7;
            return;
        }
        if (span.Length >= 6 && span[..6].SequenceEqual("[web] "u8))
        {
            _sourcePrefix = 6;
            return;
        }
        if (!IsPrefixOf(span, "[host] "u8) && !IsPrefixOf(span, "[web] "u8))
        {
            _sourcePrefix = 0;
        }
    }

    private static bool IsPrefixOf(ReadOnlySpan<byte> value, ReadOnlySpan<byte> whole) =>
        value.Length <= whole.Length && whole[..value.Length].SequenceEqual(value);

    private static byte SourcePrefix(ReadOnlySpan<byte> line, out int prefixLength)
    {
        if (line.StartsWith("[host] "u8))
        {
            prefixLength = 7;
            return SourceHost;
        }
        if (line.StartsWith("[web] "u8))
        {
            prefixLength = 6;
            return SourceWeb;
        }
        prefixLength = 0;
        return SourceNone;
    }

    private static LogTone ToneOf(ReadOnlySpan<byte> body, LogTone previous)
    {
        if (body.Length > 0 && (body[0] == (byte)' ' || body[0] == (byte)'\t'))
        {
            return previous;
        }
        if (body.StartsWith("warn:"u8))
        {
            return LogTone.Warning;
        }
        if (body.StartsWith("fail:"u8) || body.StartsWith("crit:"u8) || body.StartsWith("error:"u8))
        {
            return LogTone.Error;
        }
        if (body.IndexOf(": error "u8) >= 0)
        {
            return LogTone.Error;
        }
        if (body.IndexOf(": warning "u8) >= 0)
        {
            return LogTone.Warning;
        }
        return LogTone.Plain;
    }

    private void EndLine(ref bool changed, ref List<string>? own)
    {
        var source = SourcePrefix(_line.AsSpan(0, _lineLength), out var prefixLength);
        var body = _line.AsSpan(prefixLength, _lineLength - prefixLength);
        var tone = ToneOf(body, _lastTone[source]);
        var flags = Flags(source, tone, _cut);
        var bodyLength = body.Length;
        if (source == SourceNone && !_sayPhase && Own is not null)
        {
            own ??= [];
            own.Add(bodyLength == 0 ? "" : Encoding.UTF8.GetString(body));
        }
        lock (_gate)
        {
            while (_count > 0 && (_count >= MaxLines || _usedBytes + bodyLength > MaxBytes))
            {
                DropOldest();
            }
            var offset = _tail;
            if (bodyLength > 0)
            {
                WriteRing(offset, body);
                _tail = (offset + bodyLength) % MaxBytes;
                _usedBytes += bodyLength;
            }
            _meta[(_head + _count) % MaxLines] = new Meta
            {
                Offset = offset,
                Length = (ushort)bodyLength,
                Flags = flags,
            };
            _count++;
            _partialPresent = false;
            _partialLength = 0;
        }
        _lastTone[source] = tone;
        ResetLine();
        changed = true;
    }

    private void ResetLine()
    {
        _lineLength = 0;
        _lineUnits = 0;
        _cut = false;
        _sourcePrefix = -1;
        _escapeState = 0;
        _secretState = SecretNone;
    }

    private void PublishPartial()
    {
        if (_lineLength == 0)
        {
            lock (_gate)
            {
                _partialPresent = false;
                _partialLength = 0;
            }
            return;
        }
        var source = SourcePrefix(_line.AsSpan(0, _lineLength), out var prefixLength);
        var body = _line.AsSpan(prefixLength, _lineLength - prefixLength);
        var tone = ToneOf(body, _lastTone[source]);
        var flags = Flags(source, tone, _cut);
        lock (_gate)
        {
            while (_count > 0 && (_count >= MaxLines || _usedBytes + body.Length > MaxBytes))
            {
                DropOldest();
            }
            if (body.Length > 0)
            {
                body.CopyTo(_partial);
            }
            _partialPresent = true;
            _partialLength = body.Length;
            _partialFlags = flags;
        }
    }

    private void DropOldest()
    {
        _usedBytes -= _meta[_head].Length;
        _head = (_head + 1) % MaxLines;
        _count--;
        _first++;
    }

    private void WriteRing(int offset, ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            var chunk = offset / ChunkSize;
            var at = offset % ChunkSize;
            var take = Math.Min(data.Length, ChunkSize - at);
            var bytes = _chunks[chunk] ??= new byte[ChunkSize];
            data[..take].CopyTo(bytes.AsSpan(at, take));
            offset = (offset + take) % MaxBytes;
            data = data[take..];
        }
    }

    private void ReadRing(int offset, int length, Span<byte> into)
    {
        var done = 0;
        while (done < length)
        {
            var chunk = offset / ChunkSize;
            var at = offset % ChunkSize;
            var take = Math.Min(length - done, ChunkSize - at);
            _chunks[chunk]!.AsSpan(at, take).CopyTo(into.Slice(done, take));
            offset = (offset + take) % MaxBytes;
            done += take;
        }
    }

    private void NoteChanged()
    {
        if (Changed is null)
        {
            return;
        }
        lock (_changeGate)
        {
            _changedPending = true;
            if (_timerArmed)
            {
                return;
            }
            _timerArmed = true;
            var now = Environment.TickCount64;
            var due = _lastEventTicks == 0
                ? ChangeIntervalMs
                : (int)Math.Clamp(ChangeIntervalMs - (now - _lastEventTicks), 0, ChangeIntervalMs);
            _timer ??= new Timer(static state => ((LogBuffer)state!).FireChanged(), this, Timeout.Infinite, Timeout.Infinite);
            _timer.Change(due, Timeout.Infinite);
        }
    }

    private void FireChanged()
    {
        lock (_changeGate)
        {
            _timerArmed = false;
            _lastEventTicks = Environment.TickCount64;
            if (!_changedPending)
            {
                return;
            }
            _changedPending = false;
        }
        Changed?.Invoke();
    }
}
