using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace KidsPc.Shell;

/// <summary>The snowy night behind the welcome tour at Christmas (MainWindow.Tour.cs): stars, hills, pine trees, a tree
/// with lights, a present for each brother and falling snow. Drawn from plain shapes, like the theme backdrops.</summary>
public partial class MainWindow
{
    private static readonly string[] Bulbs = ["#FF5A5F", "#FFD23F", "#4ADE80", "#5AB8FF", "#FF9F43"];

    private void ClearScene() { TourScene.Children.Clear(); _sceneSig = ""; }   // also stops its animations

    private void DrawChristmas(double w, double h)
    {
        var sig = $"{w}x{h}|{TourNow?.Key}";
        if (sig == _sceneSig) return;
        _sceneSig = sig;
        TourScene.Children.Clear();
        var rnd = new Random(25);
        void Add(UIElement e) => TourScene.Children.Add(e);

        Add(new Rectangle { Width = w, Height = h, Fill = new LinearGradientBrush(Hex("#081631"), Hex("#2C4F86"), 90) });
        for (var i = 0; i < 130; i++)
        {
            var d = rnd.NextDouble() * 2 + 1;
            var star = new Ellipse { Width = d, Height = d, Fill = Brushes.White, Opacity = rnd.NextDouble() * 0.6 + 0.3 };
            Place(star, rnd.NextDouble() * w, rnd.NextDouble() * h * 0.6);
            if (rnd.NextDouble() < 0.3) Twinkle(star, rnd);
            Add(star);
        }
        Add(Glow(w * 0.14, h * 0.22, w * 0.30, "#FFF3C4", 0.35));
        var moon = new Ellipse { Width = 110, Height = 110, Fill = new SolidColorBrush(Hex("#FFF6D6")) };
        Place(moon, w * 0.14 - 55, h * 0.22 - 55);
        Add(moon);

        // Far hill with small pines, then the near snow the big tree and the presents stand on.
        Hill(w * 0.25, h * 0.80, w * 0.95, h * 0.55, "#9DB9E3");
        Hill(w * 0.85, h * 0.78, w * 0.90, h * 0.60, "#B4CBEE");
        foreach (var (x, y, s) in new[] { (0.05, 0.83, 150.0), (0.11, 0.86, 200), (0.30, 0.81, 110), (0.36, 0.82, 130), (0.64, 0.81, 120), (0.70, 0.83, 160), (0.95, 0.84, 190) })
            Pine(w * x, h * y, s, "#1F4D45", snow: true);
        Hill(w * 0.5, h * 0.86, w * 1.5, h * 0.50, "#EAF2FF");

        var tall = Math.Min(h * 0.58, 600);
        double tx = w * 0.86, ty = h * 0.95;
        Add(Glow(tx, ty - tall * 0.5, tall * 1.5, "#FFD98A", 0.30));
        Pine(tx, ty, tall, "#1E7A4C", snow: false);
        // Lights in rows that follow the tree's slope: two at the top, one more each row down.
        for (var row = 0; row < 7; row++)
        {
            var count = row + 2;
            var half = tall * (0.05 + row * 0.032);
            for (var i = 0; i < count; i++)
            {
                var across = -half + 2 * half * i / (count - 1);
                Bulb(tx + across, ty - tall * (0.82 - row * 0.105) + (rnd.NextDouble() - 0.5) * 14, 13, Bulbs[(row * 2 + i) % Bulbs.Length], rnd);
            }
        }
        var top = Sparkle(74, Hex("#FFD23F"));
        Place(top, tx - 37, ty - tall - 34);
        Add(top);

        // One present for each brother, with his name on the tag.
        var names = (_state?.Rules?.Family ?? []).Select(f => f.Name).Append(_state?.Rules?.Kid.Name ?? "").Where(n => n.Length > 0)
            .Distinct().Order(StringComparer.CurrentCulture).Take(3).ToList();
        (string Box, string Lid, string Ribbon)[] wraps = [("#D7373F", "#B92B33", "#FFE08A"), ("#2F6BE0", "#2456BC", "#FFFFFF"), ("#1FA971", "#188A5B", "#FFE08A")];
        for (var i = 0; i < names.Count; i++)
        {
            var size = 170 - i * 14;
            Present(w * 0.07 + i * 205, h * 0.955 - (i % 2) * 14, size, wraps[i % wraps.Length], names[i]);
        }

        // Coloured lights strung along the top.
        const double swag = 240;
        for (double x = -60; x < w; x += swag)
        {
            Add(new System.Windows.Shapes.Path
            {
                Stroke = new SolidColorBrush(Hex("#12352C")), StrokeThickness = 4,
                Data = new PathGeometry([new PathFigure(new Point(x, 0), [new QuadraticBezierSegment(new Point(x + swag / 2, 92), new Point(x + swag, 0), true)], false)]),
            });
            for (var k = 1; k < 6; k++)
            {
                var t = k / 6.0;
                Bulb(x + swag * t, 2 * t * (1 - t) * 92 + 8, 17, Bulbs[(k + (int)(x / swag) + 5) % Bulbs.Length], rnd);
            }
        }

        for (var i = 0; i < 110; i++) Flake(rnd, w, h);
        return;

        void Hill(double cx, double y, double hw, double hh, string c)
        {
            var e = new Ellipse { Width = hw, Height = hh, Fill = new SolidColorBrush(Hex(c)) };
            Place(e, cx - hw / 2, y);
            Add(e);
        }

        void Pine(double cx, double bottom, double tallness, string c, bool snow)
        {
            var trunk = new Rectangle { Width = tallness * 0.09, Height = tallness * 0.12, Fill = new SolidColorBrush(Hex("#5B3A26")) };
            Place(trunk, cx - tallness * 0.045, bottom - tallness * 0.12);
            Add(trunk);
            // Three layers from the bottom up, each a little narrower and lighter.
            for (var k = 0; k < 3; k++)
            {
                double half = tallness * (0.33 - k * 0.075), y0 = bottom - tallness * (0.10 + k * 0.25), y1 = y0 - tallness * 0.40;
                Add(new Polygon { Fill = new SolidColorBrush(Lighter(Hex(c), k * 0.07)), Points = [new(cx - half, y0), new(cx, y1), new(cx + half, y0)], StrokeLineJoin = PenLineJoin.Round });
                if (!snow) continue;
                var cap = 0.32;   // the snow on the tip of each layer
                Add(new Polygon { Fill = new SolidColorBrush(Hex("#F4F8FF")), Points = [new(cx - half * cap, y1 + (y0 - y1) * cap), new(cx, y1), new(cx + half * cap, y1 + (y0 - y1) * cap)] });
            }
        }

        void Bulb(double cx, double cy, double d, string c, Random r)
        {
            var halo = new Ellipse { Width = d * 3, Height = d * 3, Fill = new RadialGradientBrush(Color.FromArgb(0x90, Hex(c).R, Hex(c).G, Hex(c).B), Color.FromArgb(0, Hex(c).R, Hex(c).G, Hex(c).B)) };
            Place(halo, cx - d * 1.5, cy - d * 1.5);
            Twinkle(halo, r);
            Add(halo);
            var b = new Ellipse { Width = d, Height = d, Fill = new SolidColorBrush(Hex(c)) };
            Place(b, cx - d / 2, cy - d / 2);
            Add(b);
        }

        void Present(double x, double bottom, double size, (string Box, string Lid, string Ribbon) wrap, string name)
        {
            var ribbon = new SolidColorBrush(Hex(wrap.Ribbon));
            void Part(double px, double py, double pw, double ph, Brush fill, double r = 4)
            {
                var part = new Rectangle { Width = pw, Height = ph, Fill = fill, RadiusX = r, RadiusY = r };
                Place(part, px, py);
                Add(part);
            }
            double boxTop = bottom - size * 0.78, lid = size * 0.2, mid = x + size / 2;
            Part(x, boxTop, size, size * 0.78, new SolidColorBrush(Hex(wrap.Box)));
            Part(mid - size * 0.07, boxTop, size * 0.14, size * 0.78, ribbon, 0);
            Part(x - 8, boxTop - lid * 0.5, size + 16, lid, new SolidColorBrush(Hex(wrap.Lid)));
            Part(mid - size * 0.07, boxTop - lid * 0.5, size * 0.14, lid, ribbon, 0);
            foreach (var side in new[] { -1, 1 })
            {
                var loop = new Ellipse
                {
                    Width = size * 0.34, Height = size * 0.2, Stroke = ribbon, StrokeThickness = size * 0.055,
                    RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform(side * 24),
                };
                Place(loop, mid + side * size * 0.16 - size * 0.17, boxTop - lid * 0.5 - size * 0.17);
                Add(loop);
            }
            var words = new TextBlock { Text = name, FontSize = 22, Foreground = new SolidColorBrush(Hex("#18213A")) };
            words.SetResourceReference(TextBlock.FontFamilyProperty, "Display");
            var tag = new Border
            {
                Background = Brushes.White, CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 4, 12, 6), Child = words,
                RenderTransform = new RotateTransform(-6),
            };
            tag.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Place(tag, mid - tag.DesiredSize.Width / 2, boxTop + size * 0.30);
            Add(tag);
        }
    }

    private static Color Lighter(Color c, double by) =>
        Color.FromRgb((byte)(c.R + (255 - c.R) * by), (byte)(c.G + (255 - c.G) * by), (byte)(c.B + (255 - c.B) * by));

    /// <summary>One snowflake: falls the height of the screen over and over, swaying a little.</summary>
    private void Flake(Random rnd, double w, double h)
    {
        var d = rnd.NextDouble() * 7 + 3;
        var move = new TranslateTransform();
        var flake = new Ellipse { Width = d, Height = d, Fill = Brushes.White, Opacity = 0.35 + d / 16, RenderTransform = move };
        Place(flake, rnd.NextDouble() * w, 0);
        var seconds = 22 - d * 1.2 + rnd.NextDouble() * 4;   // big ones are nearer and fall faster
        var fall = new DoubleAnimation(-20, h + 20, TimeSpan.FromSeconds(seconds))
        {
            RepeatBehavior = RepeatBehavior.Forever, BeginTime = TimeSpan.FromSeconds(-rnd.NextDouble() * seconds),   // already snowing when it opens
        };
        var sway = new DoubleAnimation(-14, 14, TimeSpan.FromSeconds(2.5 + rnd.NextDouble() * 2))
        {
            AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Timeline.SetDesiredFrameRate(fall, 30);
        Timeline.SetDesiredFrameRate(sway, 30);
        move.BeginAnimation(TranslateTransform.YProperty, fall);
        move.BeginAnimation(TranslateTransform.XProperty, sway);
        TourScene.Children.Add(flake);
    }
}
