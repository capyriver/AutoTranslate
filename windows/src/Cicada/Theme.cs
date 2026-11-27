using System.Windows;
using System.Windows.Media;

namespace Cicada.App;

/// Design tokens. Every colored element binds to a resource key (SetResourceReference), so the
/// light/dark switch is one dictionary swap with no rebuild.
static class Theme
{
    public static readonly FontFamily Sans = new(new Uri("pack://application:,,,/"), "./Assets/Fonts/#Geist, Segoe UI Variable Text, Segoe UI");
    public static readonly FontFamily Mono = new(new Uri("pack://application:,,,/"), "./Assets/Fonts/#Geist Mono, Cascadia Mono, Consolas");

    static readonly Dictionary<string, string> Dark = new()
    {
        ["Bg"] = "#09090B", ["Bg2"] = "#111113", ["Surface"] = "#18181B", ["SurfaceHover"] = "#1F1F23", ["SurfacePress"] = "#26262B",
        ["Text"] = "#FAFAFA", ["Text2"] = "#A1A1AA", ["Text3"] = "#71717A", ["Border"] = "#27272A", ["BorderStrong"] = "#3F3F46",
        ["Accent"] = "#8B5CF6", ["AccentSoft"] = "#2A1F4A", ["Accent2"] = "#22D3EE", ["Accent2Soft"] = "#0E2F36",
        ["Ok"] = "#22C55E", ["OkSoft"] = "#0F2A1A", ["Warn"] = "#F59E0B", ["WarnSoft"] = "#2E2008", ["Err"] = "#EF4444", ["ErrSoft"] = "#331414",
        ["Overlay"] = "#CC09090B", ["Glass"] = "#B318181B",
    };

    static readonly Dictionary<string, string> Light = new()
    {
        ["Bg"] = "#FAFAFA", ["Bg2"] = "#F4F4F5", ["Surface"] = "#FFFFFF", ["SurfaceHover"] = "#F4F4F5", ["SurfacePress"] = "#E4E4E7",
        ["Text"] = "#09090B", ["Text2"] = "#52525B", ["Text3"] = "#71717A", ["Border"] = "#E4E4E7", ["BorderStrong"] = "#D4D4D8",
        ["Accent"] = "#7C3AED", ["AccentSoft"] = "#EDE9FE", ["Accent2"] = "#0891B2", ["Accent2Soft"] = "#CFFAFE",
        ["Ok"] = "#16A34A", ["OkSoft"] = "#DCFCE7", ["Warn"] = "#D97706", ["WarnSoft"] = "#FEF3C7", ["Err"] = "#DC2626", ["ErrSoft"] = "#FEE2E2",
        ["Overlay"] = "#CCFAFAFA", ["Glass"] = "#E6FFFFFF",
    };

    public static bool IsDark { get; private set; } = true;
    public static bool ReducedMotion { get; set; }
    public static event Action? Changed;

    public static void Apply(bool dark)
    {
        IsDark = dark;
        var res = Application.Current.Resources;
        foreach (var (k, v) in dark ? Dark : Light)
        {
            var c = (Color)ColorConverter.ConvertFromString(v);
            var b = new SolidColorBrush(c); b.Freeze();
            res[k] = b;
            res[k + "Color"] = c;
        }
        Changed?.Invoke();
    }

    /// Thin rounded dark scrollbars everywhere (the default Windows ones are light grey blocks).
    /// Cosmetic only: if anything about it fails, the default scrollbars stay and the app runs on.
    public static void InstallScrollBarStyle()
    {
        try
        {
            var track = new FrameworkElementFactory(typeof(ThinTrack), "PART_Track");
            track.SetValue(System.Windows.Controls.Primitives.Track.IsDirectionReversedProperty, true);
            track.SetValue(System.Windows.Controls.Primitives.Track.ValueProperty, new TemplateBindingExtension(System.Windows.Controls.Primitives.RangeBase.ValueProperty));
            track.SetValue(System.Windows.Controls.Primitives.Track.MinimumProperty, new TemplateBindingExtension(System.Windows.Controls.Primitives.RangeBase.MinimumProperty));
            track.SetValue(System.Windows.Controls.Primitives.Track.MaximumProperty, new TemplateBindingExtension(System.Windows.Controls.Primitives.RangeBase.MaximumProperty));
            track.SetValue(System.Windows.Controls.Primitives.Track.ViewportSizeProperty, new TemplateBindingExtension(System.Windows.Controls.Primitives.ScrollBar.ViewportSizeProperty));
            var root = new FrameworkElementFactory(typeof(System.Windows.Controls.Grid));
            root.SetValue(System.Windows.Controls.Panel.BackgroundProperty, Brushes.Transparent);
            root.AppendChild(track);
            var bar = new Style(typeof(System.Windows.Controls.Primitives.ScrollBar));
            bar.Setters.Add(new Setter(FrameworkElement.WidthProperty, 8.0));
            bar.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 8.0));
            bar.Setters.Add(new Setter(System.Windows.Controls.Control.TemplateProperty, new System.Windows.Controls.ControlTemplate(typeof(System.Windows.Controls.Primitives.ScrollBar)) { VisualTree = root }));
            bar.Seal();
            Application.Current.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = bar;
        }
        catch (Exception e) { Log.Write("scrollbar style: " + e.Message); }
    }

    /// A Track whose Thumb is a rounded bar (a Track's Thumb is a property, not a child element).
    sealed class ThinTrack : System.Windows.Controls.Primitives.Track
    {
        public ThinTrack()
        {
            var face = new FrameworkElementFactory(typeof(System.Windows.Controls.Border));
            face.SetValue(System.Windows.Controls.Border.CornerRadiusProperty, new CornerRadius(3));
            face.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "BorderStrong");
            face.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 0, 2, 0));
            Thumb = new System.Windows.Controls.Primitives.Thumb
            {
                MinHeight = 24,
                Template = new System.Windows.Controls.ControlTemplate(typeof(System.Windows.Controls.Primitives.Thumb)) { VisualTree = face },
            };
        }
    }

    public static Color C(string key) => (Color)Application.Current.Resources[key + "Color"];
    public static Brush B(string key) => (Brush)Application.Current.Resources[key];

    public static Duration Fast => new(TimeSpan.FromMilliseconds(ReducedMotion ? 0 : 140));
    public static Duration Normal => new(TimeSpan.FromMilliseconds(ReducedMotion ? 0 : 220));

    /// Vector icons (24x24 stroke paths in the Lucide style, drawn for Cicada).
    public static readonly Dictionary<string, string> Icons = new()
    {
        ["dashboard"] = "M3 3h7v9H3z M14 3h7v5h-7z M14 12h7v9h-7z M3 16h7v5H3z",
        ["voice"] = "M12 2a3 3 0 0 0-3 3v7a3 3 0 0 0 6 0V5a3 3 0 0 0-3-3z M19 10v2a7 7 0 0 1-14 0v-2 M12 19v3",
        ["devices"] = "M3 14h3a2 2 0 0 1 2 2v3a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-7a9 9 0 0 1 18 0v7a2 2 0 0 1-2 2h-1a2 2 0 0 1-2-2v-3a2 2 0 0 1 2-2h3",
        ["models"] = "M9 3v2 M15 3v2 M9 19v2 M15 19v2 M3 9h2 M3 15h2 M19 9h2 M19 15h2 M7 5h10a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V7a2 2 0 0 1 2-2z M9 9h6v6H9z",
        ["performance"] = "M22 12h-4l-3 9L9 3l-3 9H2",
        ["settings"] = "M4 21v-7 M4 10V3 M12 21v-9 M12 8V3 M20 21v-5 M20 12V3 M1 14h6 M9 8h6 M17 16h6",
        ["diagnostics"] = "M14 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8z M14 2v6h6 M9 15l2 2 4-4",
        ["play"] = "M6 4l14 8-14 8z",
        ["stop"] = "M6 6h12v12H6z",
        ["record"] = "M12 12m-6 0a6 6 0 1 0 12 0a6 6 0 1 0-12 0",
        ["trash"] = "M3 6h18 M8 6V4h8v2 M19 6l-1 14H6L5 6",
        ["check"] = "M20 6L9 17l-5-5",
        ["alert"] = "M12 9v4 M12 17h.01 M10.3 3.9L1.8 18a2 2 0 0 0 1.7 3h17a2 2 0 0 0 1.7-3L13.7 3.9a2 2 0 0 0-3.4 0z",
        ["arrow"] = "M5 12h14 M13 6l6 6-6 6",
        ["swap"] = "M7 16V4 M3 8l4-4 4 4 M17 8v12 M21 16l-4 4-4-4",
        ["gpu"] = "M2 7h20v10H2z M6 11h4v2H6z M14 11h4v2h-4z M6 17v3 M18 17v3",
        ["copy"] = "M9 9h11v11H9z M5 15H4V4h11v1",
        ["upload"] = "M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4 M17 8l-5-5-5 5 M12 3v12",
        ["minimize"] = "M5 12h14",
        ["maximize"] = "M5 5h14v14H5z",
        ["close"] = "M6 6l12 12 M18 6L6 18",
        ["lock"] = "M5 11h14v10H5z M8 11V7a4 4 0 0 1 8 0v4",
    };
}
