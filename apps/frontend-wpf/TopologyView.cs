using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using Bridge;

namespace Frontend;

/// <summary>
/// Live mesh map: glowing hexagon per node, amber pulses riding the edges
/// for in-flight traffic, a load bar under each node. Immediate-mode
/// rendering — CompositionTarget.Rendering invalidates every frame and
/// OnRender redraws from scratch; at mesh scale (tens of nodes, hundreds of
/// particles) that is far smoother than retained per-shape UIElements.
///
/// Data flows in at 10 Hz via Update(topology); animation state (positions,
/// particles, glow phase) advances per-frame with real dt, so joins glide
/// out of the scheduler, deaths collapse and fade, and pulse traffic is
/// proportional to each node's done-counter delta — real throughput, not
/// decoration.
/// </summary>
public sealed class TopologyView : FrameworkElement
{
    // palette: dark ground, one warm accent
    private static readonly Color Amber = Color.FromRgb(0xFF, 0xB3, 0x47);
    private static readonly Color AmberDim = Color.FromRgb(0x8A, 0x62, 0x28);
    private static readonly Color Ground = Color.FromRgb(0x0E, 0x0D, 0x0B);
    private static readonly Color HexFill = Color.FromRgb(0x1A, 0x17, 0x12);

    private sealed class NodeVis
    {
        public required MeshNodeInfo Info;
        public Point Pos;          // animated
        public Point Target;
        public double Scale;       // 0→1 on join, →0 on death
        public bool Alive = true;
        public double DeadFor;     // seconds since eviction
        public uint LastDone;
        public double GlowPhase = Random.Shared.NextDouble() * Math.Tau;
    }

    private sealed class Pulse
    {
        public required string FromId, ToId;
        public double T;           // 0..1 along the edge
        public double Jitter;      // perpendicular offset so streams braid
    }

    private readonly Dictionary<string, NodeVis> _nodes = new();
    private readonly List<Pulse> _pulses = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastFrame;
    private double _throughput; // smoothed tiles/s across workers
    private double _lastPoll;
    private bool _everSawMesh;

    public TopologyView()
    {
        CompositionTarget.Rendering += (_, _) => InvalidateVisual();
    }

    /// <summary>Feed a fresh 10 Hz snapshot from mesh.topology.</summary>
    public void Update(Topology topo)
    {
        _everSawMesh = true;
        double now = _clock.Elapsed.TotalSeconds;
        double dt = Math.Max(now - _lastPoll, 1e-3);
        _lastPoll = now;

        var seen = new HashSet<string>();
        uint tileDelta = 0, schedDelta = 0;
        foreach (var info in topo.Nodes)
        {
            seen.Add(info.Id);
            if (!_nodes.TryGetValue(info.Id, out var vis))
            {
                // new nodes materialize at the scheduler and glide to their slot
                var origin = SchedulerVis()?.Pos ?? new Point(0.5, 0.45);
                _nodes[info.Id] = vis = new NodeVis { Info = info, Pos = origin, Scale = 0, LastDone = info.Done };
            }
            uint delta = info.Done - vis.LastDone; // wraps correctly in unsigned math
            vis.LastDone = info.Done;
            vis.Info = info;
            vis.Alive = true;
            vis.DeadFor = 0;
            if (info.Kind == Wire.KindWorker) tileDelta += delta;
            if (info.Kind == Wire.KindScheduler) schedDelta = delta;
            SpawnPulses(info, delta);
        }
        // frontends never *serve* requests, so their own done counter stays 0 —
        // but their polls and jobs are what the scheduler's counter ticks on.
        // Ride that delta so the app↔scheduler edge shows its real traffic.
        foreach (var f in _nodes.Values.Where(n => n.Alive && n.Info.Kind == Wire.KindFrontend))
            SpawnPulses(f.Info, Math.Min(schedDelta, 2));
        foreach (var (id, vis) in _nodes)
        {
            if (!seen.Contains(id)) vis.Alive = false; // evicted → death animation
        }
        _throughput = _throughput * 0.7 + (tileDelta / dt) * 0.3;
        LayoutTargets();
    }

    private NodeVis? SchedulerVis() =>
        _nodes.Values.FirstOrDefault(n => n.Info.Kind == Wire.KindScheduler && n.Alive);

    private void SpawnPulses(MeshNodeInfo info, uint delta)
    {
        var sched = SchedulerVis();
        if (sched == null || delta == 0 || info.Kind == Wire.KindScheduler) return;
        // traffic rides the scheduler↔node edge; cap spawn so a 1000-tile
        // burst reads as "very busy", not a particle storm
        int n = (int)Math.Min(delta, 4);
        for (int i = 0; i < n; i++)
        {
            double j = (Random.Shared.NextDouble() - 0.5) * 14;
            // request out…
            _pulses.Add(new Pulse { FromId = sched.Info.Id, ToId = info.Id, T = Random.Shared.NextDouble() * 0.25, Jitter = j });
            // …response back
            _pulses.Add(new Pulse { FromId = info.Id, ToId = sched.Info.Id, T = Random.Shared.NextDouble() * 0.25, Jitter = -j });
        }
    }

    /// <summary>Scheduler center-stage, workers fanned on a ring above,
    /// frontends anchored at the bottom. Relative coords, scaled at draw.</summary>
    private void LayoutTargets()
    {
        var workers = _nodes.Values.Where(n => n.Info.Kind == Wire.KindWorker && n.Alive)
                                   .OrderBy(n => n.Info.Id).ToList();
        var fronts = _nodes.Values.Where(n => n.Info.Kind == Wire.KindFrontend && n.Alive)
                                  .OrderBy(n => n.Info.Id).ToList();
        foreach (var s in _nodes.Values.Where(n => n.Info.Kind == Wire.KindScheduler))
            s.Target = new Point(0.5, 0.48);
        for (int i = 0; i < workers.Count; i++)
        {
            // fan spanning the upper arc, symmetric around 12 o'clock
            double span = Math.Min(Math.PI * 1.15, workers.Count * 0.62);
            double a = -Math.PI / 2 + (workers.Count == 1 ? 0 : span * (i / (double)(workers.Count - 1) - 0.5));
            workers[i].Target = new Point(0.5 + 0.36 * Math.Cos(a), 0.48 + 0.34 * Math.Sin(a));
        }
        for (int i = 0; i < fronts.Count; i++)
        {
            double x = fronts.Count == 1 ? 0.5 : 0.2 + 0.6 * i / (fronts.Count - 1);
            fronts[i].Target = new Point(x, 0.9);
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        double now = _clock.Elapsed.TotalSeconds;
        double dt = Math.Clamp(now - _lastFrame, 0, 0.1);
        _lastFrame = now;

        var bounds = new Rect(0, 0, ActualWidth, ActualHeight);
        dc.DrawRectangle(new SolidColorBrush(Ground), null, bounds);
        if (ActualWidth < 50 || ActualHeight < 50) return;

        // vignette so hexagons appear lit from within the pane
        var vignette = new RadialGradientBrush(Color.FromRgb(0x17, 0x14, 0x0E), Ground)
        { Center = new Point(0.5, 0.45), GradientOrigin = new Point(0.5, 0.45), RadiusX = 0.75, RadiusY = 0.75 };
        vignette.Freeze();
        dc.DrawRectangle(vignette, null, bounds);

        // animate positions / lifecycles
        foreach (var vis in _nodes.Values)
        {
            double k = 1 - Math.Pow(0.02, dt); // framerate-independent lerp
            vis.Pos = new Point(vis.Pos.X + (vis.Target.X - vis.Pos.X) * k,
                                vis.Pos.Y + (vis.Target.Y - vis.Pos.Y) * k);
            vis.Scale += ((vis.Alive ? 1 : 0) - vis.Scale) * (1 - Math.Pow(vis.Alive ? 0.01 : 0.05, dt));
            vis.GlowPhase += dt * (1.2 + vis.Info.Load / 400.0); // busy nodes breathe faster
            if (!vis.Alive) vis.DeadFor += dt;
        }
        foreach (var dead in _nodes.Where(kv => kv.Value.DeadFor > 1.5).Select(kv => kv.Key).ToList())
            _nodes.Remove(dead);

        Point Px(Point rel) => new(rel.X * ActualWidth, rel.Y * ActualHeight);

        // ---- edges under everything
        var sched = SchedulerVis();
        if (sched != null)
        {
            var edgePen = new Pen(new SolidColorBrush(Color.FromArgb(0x2E, Amber.R, Amber.G, Amber.B)), 1.2);
            edgePen.Freeze();
            foreach (var vis in _nodes.Values)
            {
                if (vis.Info.Kind == Wire.KindScheduler || vis.Scale < 0.05) continue;
                dc.DrawLine(edgePen, Px(sched.Pos), Px(vis.Pos));
            }
        }

        // ---- pulses
        for (int i = _pulses.Count - 1; i >= 0; i--)
        {
            var p = _pulses[i];
            if (!_nodes.TryGetValue(p.FromId, out var a) || !_nodes.TryGetValue(p.ToId, out var b))
            { _pulses.RemoveAt(i); continue; }
            p.T += dt / 0.8; // edge traversal ≈ 0.8 s
            if (p.T >= 1) { _pulses.RemoveAt(i); continue; }
            Point pa = Px(a.Pos), pb = Px(b.Pos);
            var dir = new Vector(pb.X - pa.X, pb.Y - pa.Y);
            if (dir.Length < 1) continue;
            var norm = new Vector(-dir.Y, dir.X);
            norm.Normalize();
            // ease-in-out travel + perpendicular jitter braids parallel streams
            double e = p.T * p.T * (3 - 2 * p.T);
            var pos = new Point(pa.X + dir.X * e + norm.X * p.Jitter, pa.Y + dir.Y * e + norm.Y * p.Jitter);
            byte alpha = (byte)(200 * Math.Sin(p.T * Math.PI)); // fade in, fade out
            var head = new SolidColorBrush(Color.FromArgb(alpha, Amber.R, Amber.G, Amber.B));
            head.Freeze();
            dc.DrawEllipse(head, null, pos, 2.4, 2.4);
            var tail = new SolidColorBrush(Color.FromArgb((byte)(alpha / 3), Amber.R, Amber.G, Amber.B));
            tail.Freeze();
            var back = new Point(pos.X - dir.X * 0.03, pos.Y - dir.Y * 0.03);
            dc.DrawEllipse(tail, null, back, 3.6, 3.6);
        }

        // ---- nodes
        foreach (var vis in _nodes.Values.OrderBy(v => v.Info.Kind))
        {
            if (vis.Scale < 0.02) continue;
            DrawNode(dc, Px(vis.Pos), vis);
        }

        // ---- header text
        DrawText(dc, "MESH", new Point(14, 10), 11, AmberDim, bold: true);
        if (_throughput > 0.5)
            DrawText(dc, $"{_throughput:0} tiles/s", new Point(14, 26), 15, Amber, bold: true);
        if (!_everSawMesh || sched == null)
            DrawText(dc, "searching for mesh…", new Point(ActualWidth / 2 - 60, ActualHeight / 2), 13, AmberDim, bold: false);
    }

    private void DrawNode(DrawingContext dc, Point c, NodeVis vis)
    {
        double r = 30 * vis.Scale * (vis.Info.Kind == Wire.KindScheduler ? 1.25 : 1.0);
        double activity = Math.Min(1, vis.Info.Load / 1000.0);
        byte fade = (byte)(vis.Alive ? 255 : Math.Max(0, 255 - vis.DeadFor * 170));

        // breathing outer glow — brighter when loaded
        double breathe = 0.75 + 0.25 * Math.Sin(vis.GlowPhase);
        byte glowA = (byte)(fade / 255.0 * (30 + 90 * activity) * breathe);
        var glow = new RadialGradientBrush(Color.FromArgb(glowA, Amber.R, Amber.G, Amber.B),
                                           Color.FromArgb(0, Amber.R, Amber.G, Amber.B));
        glow.Freeze();
        dc.DrawEllipse(glow, null, c, r * 2.4, r * 2.4);

        // the hexagon
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            for (int i = 0; i < 6; i++)
            {
                double a = Math.PI / 6 + i * Math.PI / 3; // flat-top
                var p = new Point(c.X + r * Math.Cos(a), c.Y + r * Math.Sin(a));
                if (i == 0) g.BeginFigure(p, true, true);
                else g.LineTo(p, true, false);
            }
        }
        geo.Freeze();
        var fill = new SolidColorBrush(Color.FromArgb(fade, HexFill.R, HexFill.G, HexFill.B));
        fill.Freeze();
        byte strokeA = (byte)(fade * (vis.Info.Kind == Wire.KindScheduler ? 1.0 : 0.8));
        var stroke = new Pen(new SolidColorBrush(Color.FromArgb(strokeA, Amber.R, Amber.G, Amber.B)), 1.6);
        stroke.Freeze();
        dc.DrawGeometry(fill, stroke, geo);

        // load bar in the hexagon's belly
        double bw = r * 1.15, bh = 4;
        var barBg = new SolidColorBrush(Color.FromArgb((byte)(fade * 0.16), Amber.R, Amber.G, Amber.B));
        barBg.Freeze();
        dc.DrawRoundedRectangle(barBg, null, new Rect(c.X - bw / 2, c.Y + r * 0.35, bw, bh), 2, 2);
        if (activity > 0.01)
        {
            var barFg = new SolidColorBrush(Color.FromArgb(fade, Amber.R, Amber.G, Amber.B));
            barFg.Freeze();
            dc.DrawRoundedRectangle(barFg, null, new Rect(c.X - bw / 2, c.Y + r * 0.35, bw * activity, bh), 2, 2);
        }

        string glyph = vis.Info.Kind switch
        {
            Wire.KindScheduler => "SCHED",
            Wire.KindWorker => "WORK",
            _ => "APP",
        };
        var labelCol = Color.FromArgb(fade, 0xD8, 0xC9, 0xA8);
        DrawTextCentered(dc, glyph, new Point(c.X, c.Y - r * 0.42), 8.5, Color.FromArgb((byte)(fade * 0.55), AmberDim.R, AmberDim.G, AmberDim.B), true);
        DrawTextCentered(dc, vis.Info.Name, new Point(c.X, c.Y - 7), 11, labelCol, true);
        DrawTextCentered(dc, vis.Alive ? $"{vis.Info.Done}" : "†", new Point(c.X, c.Y + r + 6), 10,
            Color.FromArgb((byte)(fade * 0.6), 0xD8, 0xC9, 0xA8), false);
    }

    private void DrawText(DrawingContext dc, string s, Point at, double size, Color color, bool bold)
    {
        dc.DrawText(Format(s, size, color, bold), at);
    }

    private void DrawTextCentered(DrawingContext dc, string s, Point at, double size, Color color, bool bold)
    {
        var ft = Format(s, size, color, bold);
        dc.DrawText(ft, new Point(at.X - ft.Width / 2, at.Y));
    }

    private FormattedText Format(string s, double size, Color color, bool bold)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return new FormattedText(s, System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal,
                bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal),
            size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
    }
}
