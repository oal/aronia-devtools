using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

// Plays the aronia CLI for the tests. The first argument is words with commas between that say how it behaves, and the second is a folder:
//   <name>-<id>.lock  is held open by each process while it lives, and has its process id
//   go-<step>         lets a process that waits at a step go on
// The rest is what the runner under test gave.
//
//   outer      start the CLI under this one, as `dotnet aronia` does, and pass on only the first SIGTERM
//   old        doesn't know --stop-on-stdin-end
//   child      has a child that ends when its input does, as dev's host and front end do
//   left       leaves a child that holds stderr
//   wait       waits before each of the steps host, running and cleanup
//   deaf       never stops when asked
//   early      ends by SIGTERM as if it didn't listen for it yet
//   flood      writes a million lines of the host
//   imitate    the host writes dev's own lines
//   elsewhere, port, restore, broken, crash, container, outside, unbegun      the ways to end that DevRunTests has
//   hang, large, quiet, noise      for doctor
//
// whoami, apply and export are called who, check, try, apply and export here, and are told what to do by files in the folder:
//   calls              gets a line for each call: its name and arguments as JSON
//   <name>.<n>.json    the answer to the nth call of that name, else <name>.json. {plan} is the plan's path. An empty one is no answer.
//   hold-<name>        makes it wait for go-<name>, after it has written at-<name>
//   export/            what export writes beside the plan
//   seen-<name>        gets the plan as the command read it
//   files-<name>       gets the names of the files that are beside the plan then, one on each line

// UTF-8 whatever the console has. On Windows .NET writes in the console's own encoding, which is what this window doesn't read.
Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });

var words = args[0].Split(',');
var folder = args[1];
bool Is(string word) => words.Contains(word);

if (Is("outer"))
{
    return RunInner();
}
using var alive = Hold(Is("ischild") ? "child" : "cli");
if (Is("ischild"))
{
    // The child that is left behind ends by itself if the tests don't end it.
    if (Is("left"))
    {
        Thread.Sleep(TimeSpan.FromMinutes(3));
    }
    while (Console.In.Read() >= 0)
    {
    }
    return 0;
}
return args.Contains("doctor") ? Doctor() : args.Contains("apply") || args.Contains("export") || args.Contains("whoami") ? Plan() : Dev();

int Plan()
{
    var name = args.Contains("whoami") ? "who" : args.Contains("export") ? "export" : args.Contains("--check") ? "check" : args.Contains("--dry-run") ? "try" : "apply";
    var given = args[Array.FindIndex(args, a => a is "apply" or "export" or "whoami")..];
    var plan = name == "export" ? given[2] : given[1];
    using (var bytes = new MemoryStream())
    {
        using (var writer = new Utf8JsonWriter(bytes))
        {
            writer.WriteStartArray();
            writer.WriteStringValue(name);
            foreach (var argument in given)
            {
                writer.WriteStringValue(argument);
            }
            writer.WriteEndArray();
        }
        File.AppendAllText(Path.Combine(folder, "calls"), Encoding.UTF8.GetString(bytes.ToArray()) + "\n");
    }
    var count = File.ReadLines(Path.Combine(folder, "calls")).Count(l => l.StartsWith($"[\"{name}\"", StringComparison.Ordinal));
    if (File.Exists(plan))
    {
        File.Copy(plan, Path.Combine(folder, "seen-" + name), overwrite: true);
        var beside = Path.GetDirectoryName(plan)!;
        File.WriteAllLines(Path.Combine(folder, "files-" + name), Directory.GetFiles(beside, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(beside, f).Replace(Path.DirectorySeparatorChar, '/')).Order(StringComparer.Ordinal));
    }
    if (File.Exists(Path.Combine(folder, "hold-" + name)))
    {
        File.WriteAllText(Path.Combine(folder, "at-" + name), "");
        while (!File.Exists(Path.Combine(folder, "go-" + name)))
        {
            Thread.Sleep(10);
        }
    }
    var from = Path.Combine(folder, "export");
    if (name == "export" && Directory.Exists(from))
    {
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            var to = Path.Combine(Path.GetDirectoryName(plan)!, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to, overwrite: true);
        }
    }
    var answer = Path.Combine(folder, $"{name}.{count}.json");
    answer = File.Exists(answer) ? answer : Path.Combine(folder, name + ".json");
    var text = File.Exists(answer) ? File.ReadAllText(answer).Replace("{plan}", JsonEncodedText.Encode(plan).ToString(), StringComparison.Ordinal) : "";
    if (text.Length == 0)
    {
        Console.Error.WriteLine("The CLI broke at " + plan);
        return 1;
    }
    Console.Out.WriteLine(text);
    return text.Contains("\"ok\":true", StringComparison.Ordinal) && !text.Contains("\"valid\":false", StringComparison.Ordinal) ? 0 : 5;
}

int Dev()
{
    const string option = "--stop-on-stdin-end";
    var stop = new ManualResetEventSlim();
    if (Is("old") && args.Contains(option))
    {
        return Fail(1, "usage", "unknownOption", $"Unknown option '{option}'.", "See aronia dev --help.");
    }
    if (Is("early"))
    {
        Step("never");
    }
    var asked = 0L;
    void Ask()
    {
        var now = Stopwatch.GetTimestamp();
        var first = Interlocked.CompareExchange(ref asked, now, 0);
        if (Is("deaf"))
        {
            return;
        }
        if (first != 0 && Stopwatch.GetElapsedTime(first, now) >= TimeSpan.FromMilliseconds(500))
        {
            Environment.Exit(143);
        }
        stop.Set();
    }
    using var signal = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
    {
        context.Cancel = true;
        Ask();
    });
    if (args.Contains(option))
    {
        new Thread(() =>
        {
            while (Console.In.Read() >= 0)
            {
            }
            File.WriteAllText(Path.Combine(folder, "input-ended"), "");
            // The end of the input is a first request only. One that comes later is the same one.
            if (Interlocked.Read(ref asked) == 0)
            {
                Ask();
            }
        })
        { IsBackground = true }.Start();
    }
    if (Is("elsewhere"))
    {
        return Fail(5, "conflict", "devAlreadyRunning", "aronia dev is already running for this project.", "Stop the other aronia dev.");
    }
    if (Is("port"))
    {
        return Fail(1, "usage", "portInUse", "Port 5180 is already in use by something else.", "Stop what is using port 5180.");
    }
    if (Is("restore"))
    {
        Note("Run \"dotnet tool restore\" to make the \"aronia\" command available.");
        return 1;
    }
    if (Is("unbegun"))
    {
        Note("Looking around");
        stop.Wait();
        return Fail(130, "cancelled", "cancelled", "Cancelled.", null);
    }

    Note("Postgres: container aronia-dev-site (volume aronia-dev-site-pgdata) on 127.0.0.1:5433");
    using var child = Is("child") ? Child("ischild", input: true) : null;
    if (Is("left"))
    {
        _ = Child("ischild,left", input: false);
    }
    if (Is("imitate"))
    {
        Note("[host] Host: ready");
        Note("[web] Running. Press Ctrl+C to stop.");
        Note("[host] Postgres: container another-one (volume x) on 127.0.0.1:1");
        Note("That was the host");
    }
    if (Is("flood"))
    {
        using var error = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false), 1 << 16);
        for (var i = 0; i < 1_000_000; i++)
        {
            error.Write("[host] info: a line of the host, number ");
            error.Write(i);
            error.Write('\n');
        }
    }
    if (Is("broken"))
    {
        return Fail(1, "internal", "processFailed", "The host exited (exit code 1) before it was ready.", "Its output is above.");
    }
    if (!Step("host"))
    {
        return End();
    }
    Note("Host: ready");
    if (!Step("running"))
    {
        return End();
    }
    Note("Running. Press Ctrl+C to stop.");
    if (Is("crash"))
    {
        Step("crash", always: true);
        Environment.Exit(9);
    }
    if (!Is("outside"))
    {
        stop.Wait();
    }
    return End();

    int End()
    {
        Step("cleanup", evenWhenAsked: true);
        if (child is not null)
        {
            child.StandardInput.Close();
            child.WaitForExit();
        }
        if (Is("container"))
        {
            return Fail(1, "internal", "processFailed", "Couldn't stop the container aronia-dev-site, which may still be running: no", "Stop it with podman stop aronia-dev-site.");
        }
        Note("Stopped (the data stays in the volume aronia-dev-site-pgdata).");
        Console.Out.WriteLine("""{"ok":true,"data":{"stopped":true,"container":"aronia-dev-site"},"meta":{"version":"9.9.9"}}""");
        return 0;
    }

    // False when it was asked to stop instead.
    bool Step(string name, bool always = false, bool evenWhenAsked = false)
    {
        if (!Is("wait") && !always && name != "never")
        {
            return true;
        }
        var file = Path.Combine(folder, "go-" + name);
        File.WriteAllText(Path.Combine(folder, "at-" + name), "");
        while (!File.Exists(file))
        {
            if (!evenWhenAsked && stop.IsSet)
            {
                return false;
            }
            Thread.Sleep(10);
        }
        return true;
    }
}

int Doctor()
{
    if (Is("hang"))
    {
        using var child = Child("ischild", input: true);
        Thread.Sleep(Timeout.Infinite);
    }
    if (Is("quiet"))
    {
        Console.Error.Write(new string('é', 10_000) + "\u001b[31mthe end");
        return 3;
    }
    if (Is("large"))
    {
        var line = new string('x', 1023);
        for (var i = 0; i < 20 * 1024; i++)
        {
            Console.Out.WriteLine(line);
        }
    }
    if (Is("noise"))
    {
        Console.Out.WriteLine("""{"ok":true,"data":"an earlier one"}""");
        Console.Out.WriteLine("{ not an envelope");
    }
    var inputEnded = Console.In.Read() < 0;
    using var bytes = new MemoryStream();
    using (var writer = new Utf8JsonWriter(bytes))
    {
        writer.WriteStartObject();
        writer.WriteBoolean("ok", true);
        writer.WriteStartObject("data");
        writer.WriteBoolean("inputEnded", inputEnded);
        writer.WriteString("folder", Directory.GetCurrentDirectory());
        writer.WriteStartArray("arguments");
        foreach (var argument in args[2..])
        {
            writer.WriteStringValue(argument);
        }
        writer.WriteEndArray();
        writer.WriteStartObject("environment");
        foreach (var name in new[] { "ARONIA_TOKEN", "ARONIA_ENV", "ARONIA_COMMAND", "ARONIA_AGENT", "DEVTOOLS_TEST" })
        {
            writer.WriteString(name, Environment.GetEnvironmentVariable(name));
        }
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
    }
    Console.Out.WriteLine(Encoding.UTF8.GetString(bytes.ToArray()));
    if (Is("noise"))
    {
        Console.Out.WriteLine("{\"something\":\"else\"}");
        Console.Out.WriteLine("Goodbye");
    }
    return 5;
}

int RunInner()
{
    using var held = Hold("outer");
    Process? inner = null;
    var signalled = 0;
    using var ready = new ManualResetEventSlim();
    using var signal = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
    {
        context.Cancel = true;
        ready.Wait();
        if (Interlocked.Exchange(ref signalled, 1) == 0)
        {
            using var kill = Process.Start("kill", ["-TERM", inner!.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            kill.WaitForExit();
        }
    });
    inner = Self([string.Join(',', words.Where(w => w != "outer")), .. args[1..]], input: false);
    ready.Set();
    inner.WaitForExit();
    return inner.ExitCode;
}

Process Child(string behaviour, bool input) => Self([behaviour, folder], input);

static Process Self(string[] arguments, bool input)
{
    var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardInput = input };
    info.ArgumentList.Add(typeof(Program).Assembly.Location);
    foreach (var argument in arguments)
    {
        info.ArgumentList.Add(argument);
    }
    return Process.Start(info)!;
}

FileStream Hold(string name)
{
    // Written under another name first, so that nobody finds one that isn't locked yet. Others may read it, but not open it alone.
    var path = Path.Combine(folder, $"{name}-{Guid.NewGuid():N}");
    var file = new FileStream(path + ".new", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete);
    file.Write(Encoding.ASCII.GetBytes(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    file.Flush();
    File.Move(path + ".new", path + ".lock");
    return file;
}

static void Note(string line) => Console.Error.WriteLine(line);

static int Fail(int exitCode, string code, string reason, string message, string? hint)
{
    static string Text(string? text) => text is null ? "null" : $"\"{JsonEncodedText.Encode(text)}\"";
    Console.Out.WriteLine($$$"""{"ok":false,"error":{"code":{{{Text(code)}}},"reason":{{{Text(reason)}}},"message":{{{Text(message)}}},"hint":{{{Text(hint)}}}},"meta":{"version":"9.9.9"}}""");
    return exitCode;
}
