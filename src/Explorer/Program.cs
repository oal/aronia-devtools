// PROTOTYPE: three directions for Aronia's explorer, on made-up data. F1, F2 and F3 switch, F6 changes the theme.
using System.Diagnostics;
using Aronia.Explorer;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Themes.Fluent;

return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);

namespace Aronia.Explorer
{
    public sealed class App : Application
    {
        public override void Initialize() { Styles.Add(new FluentTheme()); Resources["ContentControlThemeFontFamily"] = Ui.Sans; }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                var args = desktop.Args ?? [];
                var window = new MainWindow();
                string? After(string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
                Ui.SetDark(args.Contains("--dark") || (!args.Contains("--light") && PlatformSettings?.GetColorValues().ThemeVariant == Avalonia.Platform.PlatformThemeVariant.Dark));
                window.Switch(After("--variant") ?? "A");
                if (args.Contains("--bench")) { Bench.Run(window); }
                desktop.MainWindow = window;
            }
            base.OnFrameworkInitializationCompleted();
        }
    }

    public sealed class MainWindow : Window
    {
        private readonly Store _store = new();
        private readonly ContentControl _host = new() { HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Stretch };
        private readonly StackPanel _switch = new() { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 2 };
        private readonly Dictionary<string, UserControl> _variants = [];
        public string Current { get; private set; } = "A";

        public MainWindow()
        {
            Title = "Aronia explorer (prototype)";
            (Width, Height, MinWidth, MinHeight) = (1440, 900, 900, 560);
            (Background, FontFamily) = (Ui.Ground, Ui.Sans);
            var bar = new Border
            {
                Child = _switch, Background = Ui.Ink, CornerRadius = new(8), Padding = new(4), Margin = new(0, 0, 0, 34),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom,
                BoxShadow = BoxShadows.Parse("0 4 14 0 #40000000"),
            };
            Content = new Panel { Children = { _host, bar } };
        }

        public UserControl Variant => _variants[Current];
        public GridSurface Grid => Variant switch { VariantA a => a.Grid, VariantB b => b.Grid, _ => ((VariantC)Variant).Grid };

        public void Switch(string name)
        {
            Current = name;
            if (!_variants.TryGetValue(name, out var view)) { _variants[name] = view = name switch { "B" => new VariantB(_store), "C" => new VariantC(_store), _ => new VariantA(_store) }; }
            _host.Content = view;
            _switch.Children.Clear();
            foreach (var (key, label) in (ReadOnlySpan<(string, string)>)[("A", "Workbench"), ("B", "Query line"), ("C", "Trail")])
            {
                var on = key == name;
                _switch.Children.Add(new Tap(Ui.Text($"{key}  {label}", 12.5, on ? Ui.Ink : Ui.Surface, FontWeight.Medium), () => Switch(key), label, new(9, 3), 5) { On = on, OnBrush = Ui.Surface });
            }
            _switch.Children.Add(new Tap(Ui.Icon(Ui.Half, Ui.Surface, 15), () => Ui.SetDark(!Ui.Dark), "Light or dark", new(7, 3), 5));
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            switch (e.Key)
            {
                case Key.F1: Switch("A"); break;
                case Key.F2: Switch("B"); break;
                case Key.F3: Switch("C"); break;
                case Key.F6: Ui.SetDark(!Ui.Dark); break;
                case Key.K or Key.F or Key.L when e.KeyModifiers.HasFlag(KeyModifiers.Control):
                    if (Variant is VariantA a) { a.FocusQuery(); } else if (Variant is VariantB b) { b.FocusQuery(); }
                    break;
            }
        }
    }

    /// <summary>Scrolls the grid for some seconds in a real window and prints what it cost.</summary>
    public static class Bench
    {
        public static void Run(MainWindow window)
        {
            var start = Process.GetCurrentProcess().StartTime;
            List<double> frames = [], draws = [], jumps = [];
            TimeSpan? before = null;
            var opened = 0.0;
            var idle = "";
            window.Opened += (_, _) => window.RequestAnimationFrame(Frame);

            void Frame(TimeSpan now)
            {
                if (before is null)
                {
                    opened = (DateTime.Now - start).TotalMilliseconds;
                    idle = Rss();
                }
                else { frames.Add((now - before.Value).TotalMilliseconds); (frames.Count <= 300 ? draws : jumps).Add(window.Grid.LastRenderMs); }
                before = now;
                var g = window.Grid;
                if (frames.Count < 600)
                {
                    g.ScrollTo(g.MaxX * (0.5 + 0.5 * Math.Sin(frames.Count / 60.0)), frames.Count < 300 ? g.ScrollY + 170 : g.MaxY * ((frames.Count * 37 % 300) / 300.0));
                    window.RequestAnimationFrame(Frame);
                    return;
                }
                frames.Sort(); draws.Sort(); jumps.Sort();
                string At(List<double> l) => $"median {l[l.Count / 2]:0.00}, p99 {l[l.Count * 99 / 100]:0.00}, worst {l[^1]:0.00} ms";
                Console.WriteLine($"{window.Current}: first frame {opened:0} ms after the process started, {idle} then, {Rss()} after 600 frames");
                Console.WriteLine($"   frame interval {At(frames)}");
                Console.WriteLine($"   drawing, scrolling 7 rows a frame  {At(draws)}");
                Console.WriteLine($"   drawing, jumping to another page   {At(jumps)}");
                window.Close();
            }
            static string Rss()
            {
                if (!OperatingSystem.IsLinux()) { using var p = Process.GetCurrentProcess(); return (p.WorkingSet64 >> 20) + " MB"; }
                int Read(string name) => int.Parse(File.ReadLines("/proc/self/status").First(l => l.StartsWith(name))[name.Length..].Replace("kB", "")) / 1024;
                return $"{Read("VmRSS:")} MB ({Read("RssAnon:")} its own)";
            }
        }
    }
}
