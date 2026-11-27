using System.Windows;
using System.Windows.Media;

namespace Cicada.App;

enum OrbState { Idle, Loading, Active, Listening, Translating, Speaking, Error }

/// The translation orb. Drawn every frame with DrawingContext (no layout work, frozen brushes),
/// driven by real inputs: microphone/remote RMS, synthesized-speech RMS, pipeline state and start
/// progress. Rendering subscribes to CompositionTarget.Rendering only while visible; reduced motion
/// draws a static orb.
sealed class Orb : FrameworkElement
{
    public OrbState State { get; set; } = OrbState.Idle;
    public double InputLevel { get; set; }      // 0..1 (rms)
    public double OutputLevel { get; set; }
    public double Progress { get; set; }        // 0..1 while loading
    double t, smoothIn, smoothOut, colorMix;
    Color current = Color.FromRgb(0x8B, 0x5C, 0xF6);
    TimeSpan last;
    bool hooked;

    public Orb()
    {
        IsVisibleChanged += (_, _) => Hook(IsVisible);
        Loaded += (_, _) => Hook(IsVisible);
        Unloaded += (_, _) => Hook(false);
    }

    void Hook(bool on)
    {
        if (on == hooked) return;
        hooked = on;
        if (on) CompositionTarget.Rendering += Tick; else CompositionTarget.Rendering -= Tick;
    }

    void Tick(object? s, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        if (now == last) return;
        double dt = last == TimeSpan.Zero ? 1 / 60.0 : Math.Min(0.1, (now - last).TotalSeconds);
        last = now;
        if (!Theme.ReducedMotion) t += dt;
        smoothIn += (Level(InputLevel) - smoothIn) * Math.Min(1, dt * 14);
        smoothOut += (Level(OutputLevel) - smoothOut) * Math.Min(1, dt * 14);
        var target = Target();
        colorMix = Math.Min(1, colorMix + dt * 4);
        current = Lerp(current, target, Math.Min(1, dt * 5));
        InvalidateVisual();
    }

    static double Level(double rms) => rms <= 1e-5 ? 0 : Math.Clamp((20 * Math.Log10(rms) + 55) / 45, 0, 1);

    Color Target() => State switch
    {
        OrbState.Listening => Theme.C("Accent2"),
        OrbState.Translating => Lerp(Theme.C("Accent"), Theme.C("Accent2"), 0.5 + 0.5 * Math.Sin(t * 2.2)),
        OrbState.Speaking => Theme.C("Accent"),
        OrbState.Active => Lerp(Theme.C("Accent"), Theme.C("Ok"), 0.25),
        OrbState.Error => Theme.C("Err"),
        OrbState.Loading => Theme.C("Accent"),
        _ => Theme.C("Accent"),
    };

    static Color Lerp(Color a, Color b, double f) =>
        Color.FromRgb((byte)(a.R + (b.R - a.R) * f), (byte)(a.G + (b.G - a.G) * f), (byte)(a.B + (b.B - a.B) * f));

    static SolidColorBrush Solid(Color c, byte alpha) { var b = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B)); b.Freeze(); return b; }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        var c = new Point(w / 2, h / 2);
        double r0 = Math.Min(w, h) * 0.30;
        double breath = State == OrbState.Idle ? 0.03 * Math.Sin(t * 1.4) : 0;
        double react = State switch
        {
            OrbState.Listening => smoothIn * 0.16,
            OrbState.Speaking => smoothOut * 0.16,
            _ => Math.Max(smoothIn, smoothOut) * 0.06,
        };
        double r = r0 * (1 + breath + react);
        var col = current;
        bool idle = State is OrbState.Idle;

        // Ambient glow (subtle; stronger when something is happening).
        double glowA = idle ? 0.22 : 0.38 + 0.25 * Math.Max(smoothIn, smoothOut);
        var glow = new RadialGradientBrush(new GradientStopCollection
        {
            new(Color.FromArgb((byte)(glowA * 255), col.R, col.G, col.B), 0),
            new(Color.FromArgb(0, col.R, col.G, col.B), 1),
        }) { Center = new Point(0.5, 0.5), GradientOrigin = new Point(0.5, 0.5), RadiusX = 0.5, RadiusY = 0.5 };
        glow.Freeze();
        dc.DrawEllipse(glow, null, c, r * 1.9, r * 1.9);

        // Reactive ring of bars (listening / speaking): the actual level, spread around the orb.
        if (State is OrbState.Listening or OrbState.Speaking)
        {
            double lvl = State == OrbState.Listening ? smoothIn : smoothOut;
            var pen = new Pen(Solid(col, 200), 3) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }; pen.Freeze();
            int n = 64;
            for (int i = 0; i < n; i++)
            {
                double a = i * 2 * Math.PI / n;
                double wobble = 0.5 + 0.5 * Math.Sin(t * 6 + i * 0.7) * Math.Sin(t * 2.3 + i * 0.31);
                double len = r * (0.06 + 0.32 * lvl * wobble);
                var p1 = new Point(c.X + Math.Cos(a) * (r * 1.12), c.Y + Math.Sin(a) * (r * 1.12));
                var p2 = new Point(c.X + Math.Cos(a) * (r * 1.12 + len), c.Y + Math.Sin(a) * (r * 1.12 + len));
                dc.DrawLine(pen, p1, p2);
            }
        }

        // Body: glassy sphere with a moving inner light.
        double lx = 0.35 + 0.12 * Math.Sin(t * 0.7), ly = 0.30 + 0.10 * Math.Cos(t * 0.9);
        var body = new RadialGradientBrush(new GradientStopCollection
        {
            new(Lerp(col, Colors.White, 0.35), 0),
            new(col, 0.45),
            new(Lerp(col, Color.FromRgb(9, 9, 11), 0.75), 1),
        }) { GradientOrigin = new Point(lx, ly), Center = new Point(0.5, 0.5), RadiusX = 0.62, RadiusY = 0.62 };
        body.Freeze();
        var edge = new Pen(Solid(Colors.White, 40), 1); edge.Freeze();
        dc.DrawEllipse(body, edge, c, r, r);

        // Translating: energy arcs orbiting inside.
        if (State is OrbState.Translating or OrbState.Loading)
        {
            for (int k = 0; k < 3; k++)
            {
                double a0 = t * (1.6 + k * 0.5) + k * 2.1;
                var pen = new Pen(Solid(k % 2 == 0 ? Theme.C("Accent2") : Colors.White, (byte)(110 - k * 25)), 2.2 - k * 0.4) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                pen.Freeze();
                dc.DrawGeometry(null, pen, Arc(c, r * (0.62 + k * 0.12), a0, a0 + 1.2 + 0.4 * k));
            }
        }

        // Loading: real progress arc around the orb.
        if (State == OrbState.Loading)
        {
            var track = new Pen(Solid(Theme.C("Border"), 255), 3); track.Freeze();
            dc.DrawEllipse(null, track, c, r * 1.22, r * 1.22);
            if (Progress > 0.001)
            {
                var pen = new Pen(Solid(Theme.C("Accent2"), 255), 3) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }; pen.Freeze();
                dc.DrawGeometry(null, pen, Arc(c, r * 1.22, -Math.PI / 2, -Math.PI / 2 + 2 * Math.PI * Math.Min(0.999, Progress)));
            }
        }

        // Active: small green status dot.
        if (State is OrbState.Active or OrbState.Listening or OrbState.Speaking or OrbState.Translating)
        {
            var dot = new Point(c.X + r * 0.72, c.Y - r * 0.72);
            dc.DrawEllipse(Solid(Theme.C("Ok"), 60), null, dot, 11, 11);
            dc.DrawEllipse(Solid(Theme.C("Ok"), 255), null, dot, 5.5, 5.5);
        }
        if (State == OrbState.Error)
        {
            var pen = new Pen(Solid(Colors.White, 230), 3.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }; pen.Freeze();
            dc.DrawLine(pen, new Point(c.X, c.Y - r * 0.28), new Point(c.X, c.Y + r * 0.08));
            dc.DrawEllipse(Solid(Colors.White, 230), null, new Point(c.X, c.Y + r * 0.26), 2.6, 2.6);
        }
    }

    static Geometry Arc(Point c, double r, double a0, double a1)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(c.X + r * Math.Cos(a0), c.Y + r * Math.Sin(a0)), false, false);
            ctx.ArcTo(new Point(c.X + r * Math.Cos(a1), c.Y + r * Math.Sin(a1)), new Size(r, r), 0, (a1 - a0) % (2 * Math.PI) > Math.PI, SweepDirection.Clockwise, true, false);
        }
        g.Freeze();
        return g;
    }
}
