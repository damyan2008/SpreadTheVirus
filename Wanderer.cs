using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace OnScreenGifs;

// Moves an overlay on its own, in one of two modes:
// - Move randomly: walks in a straight line to a random point on any monitor, pauses, repeats.
// - Follow manual path: walks the drawn points one by one, then back again (ping-pong), pausing
//   only at both ends.
// It turns (flips) to face the way it walks. Path points can also rotate it: reaching a point
// adds that point's degrees and reaching it again on the way back takes them off. The two ends
// are where it turns around: an end's turn lasts for the whole trip that starts there, until it
// reaches the other end. A point can flip it the same way, around its own (tilted) axis: on a
// wall that turns it around. Facing its way is still checked after, so on level ground a flip
// that would make it walk backwards gets turned back.
//
// Random walks also obey the global areas (AreaMap) when the image's UseAreas is on: they stay
// inside the keep-in areas and go around the avoid areas, walking a route of straight legs.
//
// Works in physical screen pixels through Win32, so a walk from one monitor to another with a
// different scale stays correct. Targets are where the overlay's CENTER should go. The position
// is kept as a double so slow speeds (under one pixel per frame) still move smoothly.
sealed class Wanderer : IDisposable
{
    const double FacingDeadZone = 2; // px; a nearly vertical walk keeps the current facing

    readonly OverlayWindow window;
    readonly MovementSettings settings;
    readonly DispatcherTimer pauseTimer;
    DateTime pauseEndsUtc;
    double cx, cy;             // the overlay's center, as we last placed it (physical px)
    int placedLeft, placedTop; // where we last put the window, to notice outside moves
    bool positionKnown;
    bool running;
    bool frozen;
    bool disposed;
    bool facedUpsideDown; // UpsideDown when the facing was last set
    string? lastProblem;  // why the last random walk around the areas couldn't be planned (logged once)

    public Wanderer(OverlayWindow window, MovementSettings settings)
    {
        this.window = window;
        this.settings = settings;
        pauseTimer = new DispatcherTimer(DispatcherPriority.Normal, window.Dispatcher);
        pauseTimer.Tick += (_, _) =>
        {
            pauseTimer.Stop();
            settings.PauseRemaining = 0;
            StartWalk();
        };
    }

    bool PathMode => !settings.Enabled && settings.FollowPath && settings.Path is { Count: >= 2 };
    bool ShouldMove => settings.Enabled || PathMode;

    // True while it is walking (not pausing, not stopped).
    public bool IsWalking => running && settings.TargetX != null;

    // Edit mode, path drawing or an invisible window stops everything; the state is kept for later.
    public bool Frozen
    {
        get => frozen;
        set
        {
            if (frozen == value) return;
            frozen = value;
            Update();
        }
    }

    // Starts or stops to match the settings and the window state. Call after any change.
    public void Update()
    {
        bool shouldRun = ShouldMove && !frozen && !disposed && window.IsVisible;
        if (shouldRun == running) return;
        running = shouldRun;

        if (!running)
        {
            MotionClock.Remove(this);
            if (pauseTimer.IsEnabled)
            {
                settings.PauseRemaining = Math.Max(0, (pauseEndsUtc - DateTime.UtcNow).TotalSeconds);
                pauseTimer.Stop();
            }
            return;
        }

        positionKnown = false; // it may have been dragged or moved meanwhile
        if (settings.TargetX != null && settings.TargetY != null)
        {
            FaceTowardsTarget();
            MotionClock.Add(this);
        }
        else StartPause(settings.PauseRemaining);
    }

    // The mode changed: drop the walk in progress and start over in the new mode.
    public void Restart()
    {
        MotionClock.Remove(this);
        pauseTimer.Stop();
        running = false;
        settings.TargetX = settings.TargetY = null;
        settings.Route = null;
        settings.PauseRemaining = 0;
        Update();
    }

    // The areas changed: a random walk in progress is replanned from where it is now.
    public void ReplanAroundAreas()
    {
        if (settings.Enabled && settings.UseAreas && settings.TargetX != null) Restart();
    }

    // Seconds of pause left, for saving.
    public void WriteState()
    {
        if (pauseTimer.IsEnabled)
            settings.PauseRemaining = Math.Round(Math.Max(0, (pauseEndsUtc - DateTime.UtcNow).TotalSeconds), 2);
    }

    public void Dispose()
    {
        if (disposed) return;
        WriteState();
        disposed = true;
        running = false;
        MotionClock.Remove(this);
        pauseTimer.Stop();
    }

    void StartPause(double seconds)
    {
        MotionClock.Remove(this);
        if (seconds <= 0)
        {
            StartWalk();
            return;
        }
        settings.PauseRemaining = seconds;
        pauseEndsUtc = DateTime.UtcNow.AddSeconds(seconds);
        pauseTimer.Interval = TimeSpan.FromSeconds(seconds);
        pauseTimer.Start();
    }

    void StartWalk()
    {
        if (!running) return;
        if (!PickTarget())
        {
            // Nowhere to go for now (e.g. boxed in by areas): try again after a pause.
            settings.TargetX = settings.TargetY = null;
            StartPause(Math.Max(3, NextPause()));
            return;
        }
        if (PathMode && !settings.Loop) PoseTo(WalkingPose()); // first: it changes which way it should face
        FaceTowardsTarget();
        window.SaveSoon();
        MotionClock.Add(this);
    }

    // Called by the clock once per frame while walking. Returns false when it stopped walking.
    public bool Step(double seconds)
    {
        if (!running || settings.TargetX is not double tx || settings.TargetY is not double ty) return false;
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero || !Native.GetWindowRect(hwnd, out var rect)) return true;
        int w = rect.Right - rect.Left, h = rect.Bottom - rect.Top;

        // Start from where the window really is if something else moved it (drag, resize, DPI change).
        if (!positionKnown || rect.Left != placedLeft || rect.Top != placedTop)
        {
            cx = rect.Left + w / 2.0;
            cy = rect.Top + h / 2.0;
            positionKnown = true;
        }

        // The rotation changed mid-walk (e.g. from the manager) and it went over or back past 90°.
        if (UpsideDown != facedUpsideDown) FaceTowardsTarget();

        double dx = tx - cx, dy = ty - cy;
        double distance = Math.Sqrt(dx * dx + dy * dy); // Pythagoras: length of the straight path
        double speedPx = settings.Speed * VisualTreeHelper.GetDpi(window).DpiScaleX;
        double step = speedPx * seconds;

        bool arrived = step >= distance;
        if (arrived)
        {
            cx = tx;
            cy = ty;
        }
        else
        {
            cx += dx / distance * step; // move along the line by `step`
            cy += dy / distance * step;
        }
        int newLeft = (int)Math.Round(cx - w / 2.0), newTop = (int)Math.Round(cy - h / 2.0);
        if (newLeft != placedLeft || newTop != placedTop) // slow walks move less than a pixel per frame
        {
            placedLeft = newLeft;
            placedTop = newTop;
            // A normal move: WPF must see it, or its next redraw puts the window back where it
            // thinks it is (measured: skipping it made the overlay jump back every other frame).
            Native.SetWindowPos(hwnd, IntPtr.Zero, placedLeft, placedTop, 0, 0,
                Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
        }

        if (!arrived) return true;
        if (!PathMode && settings.Route is { Count: > 0 } route)
        {
            // A corner of a route around the areas: on to the next leg without pausing.
            settings.TargetX = route[0].X;
            settings.TargetY = route[0].Y;
            route.RemoveAt(0);
            if (route.Count == 0) settings.Route = null;
            FaceTowardsTarget();
            window.SaveSoon();
            return true;
        }
        settings.TargetX = settings.TargetY = null;
        window.SaveSoon();
        if (PathMode)
        {
            if (settings.Loop) // every lap: this point's turn and flip, on top of the pose so far
            {
                var point = settings.Path![Math.Clamp(settings.PathIndex, 0, settings.Path.Count - 1)];
                PoseTo(new PathPose(settings.PathTurned, settings.PathFlipped).Then(PathPose.Of(point)));
            }
            if (!AdvancePath())
            {
                StartWalk(); // a middle point of the path: keep going (and turn)
                return IsWalking;
            }
            PoseTo(WalkingPose()); // an end: take on its turn and flip for the trip back
        }
        StartPause(NextPause());
        return IsWalking;
    }

    // Moves on to the next path point. Returns true when the one just reached was an end.
    bool AdvancePath()
    {
        int last = settings.Path!.Count - 1;
        int i = Math.Clamp(settings.PathIndex, 0, last);
        if (settings.Loop) // round and round: never an end
        {
            settings.PathForward = true;
            settings.PathIndex = i == last ? 0 : i + 1;
            return false;
        }
        bool atEnd = settings.PathForward ? i == last : i == 0;
        if (atEnd) settings.PathForward = !settings.PathForward; // turn around and backtrack
        settings.PathIndex = Math.Clamp(settings.PathForward ? i + 1 : i - 1, 0, last);
        return atEnd;
    }

    // The path's pose while walking to the current target (and while pausing at the end this
    // trip started from). Points act in order, in the image's own frame: a forward trip is the
    // start point's action, then the middle points passed so far; a trip back is the middle
    // points not yet passed back, then the far end's action. So reaching a point again on the
    // way back takes its action off, and each end's action lasts its whole trip.
    PathPose WalkingPose()
    {
        var path = settings.Path!;
        int target = Math.Clamp(settings.PathIndex, 0, path.Count - 1);
        int lastMiddle = Math.Min(settings.PathForward ? target - 1 : target, path.Count - 2);
        var pose = settings.PathForward ? PathPose.Of(path[0]) : PathPose.None;
        for (int i = 1; i <= lastMiddle; i++) pose = pose.Then(PathPose.Of(path[i]));
        return settings.PathForward ? pose : pose.Then(PathPose.Of(path[^1]));
    }

    // Changes the overlay from the path pose applied so far to `wanted`, around its own axis,
    // keeping whatever rotation or flip it had on top (from the user or from facing its way).
    void PoseTo(PathPose wanted)
    {
        var current = new PathPose(settings.PathTurned, settings.PathFlipped);
        var change = current.Inverse().Then(wanted);
        settings.PathTurned = OverlayWindow.NormalizeAngle(Math.Round(wanted.Turn, 1));
        settings.PathFlipped = wanted.Mirrored;
        if (Math.Abs(OverlayWindow.NormalizeAngle(change.Turn)) < 0.05 && !change.Mirrored) return;
        window.TurnOwnAxis(change.Turn, change.Mirrored);
    }

    // A new path replaces this one: take off the turns and flips it applied.
    public void ResetPathPose() => PoseTo(PathPose.None);

    double NextPause()
    {
        if (settings.PauseMode == PauseMode.Fixed) return Math.Max(0, settings.PauseSeconds);
        double min = Math.Max(0, Math.Min(settings.PauseMinSeconds, settings.PauseMaxSeconds));
        double max = Math.Max(0, Math.Max(settings.PauseMinSeconds, settings.PauseMaxSeconds));
        return min + Random.Shared.NextDouble() * (max - min);
    }

    bool PickTarget()
    {
        settings.Route = null;
        if (PathMode)
        {
            var point = settings.Path![Math.Clamp(settings.PathIndex, 0, settings.Path.Count - 1)];
            settings.TargetX = point.X;
            settings.TargetY = point.Y;
            return true;
        }

        // A random spot where the whole window fits inside one monitor's work area (the screen
        // without the taskbar). Bigger monitors are picked more often, so the spread looks even.
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero || !Native.GetWindowRect(hwnd, out var rect)) return false;
        int w = rect.Right - rect.Left, h = rect.Bottom - rect.Top;

        var areas = RandomWalkAreas(settings.Monitors);
        if (areas.Count == 0) return false;

        var manager = window.Manager;
        if (settings.UseAreas && manager.AreasApply)
        {
            double scale = VisualTreeHelper.GetDpi(window).DpiScaleX;
            var route = AreaMap.PlanRandom(manager.Areas, Native.Monitors(), rect.Left + w / 2.0, rect.Top + h / 2.0,
                w / scale, h / scale, areas, out string? problem);
            if (problem != lastProblem && problem != null)
                OverlayManager.Log($"{window.Key} can't walk around the areas: {problem}. It tries again after a pause.");
            lastProblem = problem;
            if (route is not { Count: > 0 }) return false;
            settings.TargetX = route[0].X;
            settings.TargetY = route[0].Y;
            route.RemoveAt(0);
            settings.Route = route.Count > 0 ? route : null;
            return true;
        }
        double total = 0;
        foreach (var a in areas) total += (double)(a.Right - a.Left) * (a.Bottom - a.Top);
        double pick = Random.Shared.NextDouble() * total;
        var area = areas[^1];
        foreach (var a in areas)
        {
            pick -= (double)(a.Right - a.Left) * (a.Bottom - a.Top);
            if (pick <= 0) { area = a; break; }
        }

        // The window size on that monitor may differ (another scale), but close enough: a little
        // overhang at the edge is better than never reaching it.
        int spanX = Math.Max(0, area.Right - area.Left - w);
        int spanY = Math.Max(0, area.Bottom - area.Top - h);
        settings.TargetX = area.Left + Random.Shared.Next(spanX + 1) + w / 2.0;
        settings.TargetY = area.Top + Random.Shared.Next(spanY + 1) + h / 2.0;
        return true;
    }

    // Work areas of the chosen monitors; all of them if none is chosen or none of the chosen is connected.
    static List<Native.RECT> RandomWalkAreas(List<string>? chosen)
    {
        var monitors = Native.Monitors();
        var areas = new List<Native.RECT>();
        if (chosen is { Count: > 0 })
            foreach (var m in monitors)
                if (chosen.Contains(m.Device, StringComparer.OrdinalIgnoreCase)) areas.Add(m.Work);
        if (areas.Count == 0)
            foreach (var m in monitors) areas.Add(m.Work);
        return areas;
    }

    // Tilted more than 90° either way. Flipping mirrors the tilt but keeps its size, so this
    // doesn't change when it flips.
    bool UpsideDown => Math.Abs(window.Rotation) > 90;

    // Flips the overlay so it faces the walking direction. Upside down, the image's left and
    // right are swapped on screen, so it then needs the opposite facing.
    void FaceTowardsTarget()
    {
        facedUpsideDown = UpsideDown;
        if (settings.TargetX is not double tx) return;
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero || !Native.GetWindowRect(hwnd, out var rect)) return;
        double dx = tx - (rect.Left + rect.Right) / 2.0;
        if (Math.Abs(dx) < FacingDeadZone) return;
        var wanted = dx < 0 ? FacingDirection.Left : FacingDirection.Right;
        if (facedUpsideDown) wanted = OverlayEntry.Opposite(wanted);
        if (window.CurrentFacing != wanted) window.Flip();
    }
}

// A rotation followed by a mirror in the image's own frame (mirror inside the rotation, like the
// window draws it). Turns and mirrors don't commute, so poses combine in order.
readonly record struct PathPose(double Turn, bool Mirrored)
{
    public static readonly PathPose None = new(0, false);
    public static PathPose Of(PathPoint p) => new(p.Rotate, p.Flip);
    // This, then `next` in the frame this leaves: mirrored, a turn goes the other way.
    public PathPose Then(PathPose next) => new(Turn + (Mirrored ? -next.Turn : next.Turn), Mirrored ^ next.Mirrored);
    public PathPose Inverse() => new(Mirrored ? Turn : -Turn, Mirrored);
}

// Drives all walking overlays from WPF's per-frame Rendering event, hooked up only while at
// least one is walking (pausing ones use a timer), so nothing runs at 60 fps when all are still.
static class MotionClock
{
    // Each move of a transparent WPF window waits for WPF's render thread (it repositions the
    // window when it redraws it), and that wait grows with every GIF on screen. So moves are
    // capped instead of done on every screen refresh. Measured with 5 GIFs on two monitors:
    // UI response 6.5 ms avg / 16.6 ms p95 uncapped -> 1.1 / 7.0 ms at 30 per second.
    public const double MovesPerSecond = 30;
    static readonly double MinStepSeconds = 1.0 / MovesPerSecond;

    static readonly List<Wanderer> Walkers = new();
    static TimeSpan last;
    static bool hooked;

    public static void Add(Wanderer w)
    {
        if (Walkers.Contains(w)) return;
        Walkers.Add(w);
        if (hooked) return;
        hooked = true;
        last = TimeSpan.Zero;
        CompositionTarget.Rendering += OnRendering;
    }

    public static void Remove(Wanderer w)
    {
        Walkers.Remove(w);
        if (Walkers.Count > 0 || !hooked) return;
        hooked = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    static void OnRendering(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        if (now == last) return; // Rendering can fire more than once per frame
        if (last != TimeSpan.Zero && (now - last).TotalSeconds < MinStepSeconds * 0.9) return;
        double seconds = last == TimeSpan.Zero ? 0 : Math.Min(0.2, (now - last).TotalSeconds);
        last = now;
        foreach (var w in Walkers.ToArray())
            if (!w.Step(seconds)) Walkers.Remove(w);
        if (Walkers.Count == 0 && hooked)
        {
            hooked = false;
            CompositionTarget.Rendering -= OnRendering;
        }
    }
}
