using Aronia.DevTools;
using Aronia.DevTools.Core;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;

var settings = App.Load(args);
return AppBuilder.Configure(() => new App(args, settings)).UsePlatformDetect().With(Tuning.Skia).With(Tuning.X11(args, settings)).StartWithClassicDesktopLifetime(args);

namespace Aronia.DevTools
{
    public static class Tuning
    {
        /// <summary>For the platforms that draw on the graphics card. The window draws text and flat rectangles, so a small cache is enough.</summary>
        public static SkiaOptions Skia => new() { MaxGpuResourceSizeBytes = 16 << 20 };

        /// <summary>
        /// On Linux the processor draws a window that was of ordinary size last time. The graphics driver alone takes 60 MB and
        /// most of the start time. In a large window the processor is too slow: 22 ms a frame at 2560 by 1360, against 6.
        /// </summary>
        public static X11PlatformOptions X11(string[] args, Settings settings) =>
            args.Contains("--gpu") || (settings.Pixels is 0 or > 1_500_000 && !args.Contains("--cpu")) ? new() : new() { RenderingMode = [X11RenderingMode.Software] };
    }

    public sealed class App(string[] args, Settings settings) : Application
    {
        public App() : this([], Settings.Load(null)) { }
        public override void Initialize()
        {
            // The menu bar on macOS shows it.
            Name = "Aronia DevTools";
            Theme.Install(this);
        }

        /// <summary>The one place that chooses where content comes from.</summary>
        private static IEnvironments Environments(bool demo, bool bench) => demo || bench ? new Demo.DemoEnvironments(bench ? new Demo.NoPace() : null) : new Host.Environments();

        /// <summary>And where the project on this machine comes from.</summary>
        private static IProjects Projects(bool demo, bool bench) => demo || bench ? new Demo.DemoProjects(bench ? new Demo.NoPace() : null) : new Host.LocalProjects();

        private static string? After(string[] args, string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;

        /// <summary>The demonstration has settings of its own, and a measurement neither reads nor leaves any.</summary>
        public static Settings Load(string[] args) =>
            Settings.Load(args.Contains("--bench") ? null : Path.Combine(After(args, "--config") ?? Settings.Folder, args.Contains("--demo") ? "demo.json" : "settings.json"));

        /// <summary>Keeps the first window within a screen that is smaller than it, with room for its title bar.</summary>
        private static void Fit(MainWindow window)
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            if (window.Screens.Primary is not { } screen) { return; }
            var (wide, high) = (screen.WorkingArea.Width / screen.Scaling, screen.WorkingArea.Height / screen.Scaling - 40);
            (window.Width, window.Height) = (Math.Max(window.MinWidth, Math.Min(window.Width, wide)), Math.Max(window.MinHeight, Math.Min(window.Height, high)));
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                var (demo, bench) = (args.Contains("--demo"), args.Contains("--bench"));
                if (args.Contains("--dark")) { settings.Theme = ThemeChoice.Dark; }
                if (args.Contains("--light")) { settings.Theme = ThemeChoice.Light; }
                if (bench)
                {
                    settings.Environment = Demo.DemoEnvironments.Local.AbsoluteUri;
                    if (After(args, "--size")?.Split('x') is [var w, var h] && int.TryParse(w, out var wide) && int.TryParse(h, out var high)) { (settings.Width, settings.Height) = (wide, high); }
                }
                var window = new MainWindow(Environments(demo, bench), settings, Projects(demo, bench));
                window.Icon = new(AssetLoader.Open(new("avares://aronia-devtools/Assets/aronia.ico")));
                window.FollowTheme();
                if (PlatformSettings is { } platform) { platform.ColorValuesChanged += (_, _) => window.FollowTheme(); }
                if (bench) { Bench.Run(window); } else { Fit(window); }
                desktop.MainWindow = window;
            }
            base.OnFrameworkInitializationCompleted();
        }
    }
}
