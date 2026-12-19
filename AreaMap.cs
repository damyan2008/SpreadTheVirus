using System;
using System.Collections.Generic;
using System.Linq;

namespace OnScreenGifs;

// Plans random walks around the global areas (all coordinates in physical screen px).
//
// The desktop is cut into a grid of small square cells. For one image, a cell is "free" when
// the image, centered on that cell, would be inside the keep-in areas (if any are active) and
// touch no avoid area. The image's size counts, so it never squeezes through a gap narrower
// than itself. Its size is scaled per monitor, as Windows does when it crosses to one with
// another display scale.
//
// A plan: flood-fill the free cells reachable from the image, pick one of them at random (on the
// chosen monitors), find the way there with A*, then straighten it into a few corner points.
//
// Areas of the same kind that overlap, touch or are within MergeGap px of each other act as one:
// the gap between them is filled in (only for walking; they are still drawn separately).
static class AreaMap
{
    public const int MergeGap = 12;
    const double TargetCells = 200_000; // grid size budget: cells get bigger on huge desktops

    static Grid? cache;

    // Areas or monitors changed: the grid is rebuilt on the next plan.
    public static void Invalidate() => cache = null;

    public static bool AnyActive(IReadOnlyList<Area> areas) => areas.Any(a => a.Active && a.Width > 0 && a.Height > 0);

    // A route from (startX, startY) to a random reachable point: the corners to walk through,
    // the last one being the destination. Null if there is nowhere to go; `problem` says why.
    // dipW/dipH: the image's on-screen box in DIPs. workAreas: where the destination may be.
    public static List<PathPoint>? PlanRandom(IReadOnlyList<Area> areas, List<Native.Monitor> monitors,
        double startX, double startY, double dipW, double dipH, List<Native.RECT> workAreas, out string? problem)
    {
        problem = null;
        if (monitors.Count == 0)
        {
            problem = "no monitors found";
            return null;
        }
        var grid = cache;
        string layout = Grid.LayoutOf(monitors);
        if (grid == null || grid.Layout != layout) cache = grid = new Grid(areas, monitors, layout);
        return grid.PlanRandom(startX, startY, dipW, dipH, workAreas, out problem);
    }

    readonly record struct Box(double L, double T, double R, double B)
    {
        public bool Contains(double x, double y) => x >= L && x <= R && y >= T && y <= B;
    }

    // The areas of one kind plus the fillers that join close neighbors.
    static List<Box> Merged(IEnumerable<Area> areas)
    {
        var boxes = areas.Select(a => new Box(a.X, a.Y, a.X + a.Width, a.Y + a.Height)).ToList();
        int count = boxes.Count;
        for (int i = 0; i < count; i++)
            for (int j = i + 1; j < count; j++)
            {
                Box a = boxes[i], b = boxes[j];
                double gapX = Math.Max(a.L, b.L) - Math.Min(a.R, b.R); // > 0: apart side by side
                double gapY = Math.Max(a.T, b.T) - Math.Min(a.B, b.B);
                if (gapX > MergeGap || gapY > MergeGap || (gapX <= 0 && gapY <= 0)) continue; // far apart, or already overlapping
                // The box between them: across the gap where they are apart, along their shared span where they aren't.
                double l = gapX > 0 ? Math.Min(a.R, b.R) : Math.Max(a.L, b.L);
                double r = gapX > 0 ? Math.Max(a.L, b.L) : Math.Min(a.R, b.R);
                double t = gapY > 0 ? Math.Min(a.B, b.B) : Math.Max(a.T, b.T);
                double bt = gapY > 0 ? Math.Max(a.T, b.T) : Math.Min(a.B, b.B);
                boxes.Add(new Box(l, t, r, bt));
            }
        return boxes;
    }

    sealed class Grid
    {
        public readonly string Layout;
        readonly List<Native.Monitor> monitors;
        readonly int ox, oy, cell, cols, rows;
        readonly sbyte[] monitorOf;  // per cell: the monitor its center is on, or -1
        readonly int[] avoidSum;     // prefix sums over cells touching an avoid area
        readonly int[] outsideSum;   // prefix sums over cells not fully inside the keep-in areas
        readonly bool hasKeepIn;
        // Scratch for one plan, reused so planning doesn't churn the large-object heap.
        readonly bool[] free;
        readonly int[] stamp, came;
        readonly float[] cost;
        int generation;

        public static string LayoutOf(List<Native.Monitor> monitors) => string.Join("|", monitors.Select(m =>
            $"{m.Bounds.Left},{m.Bounds.Top},{m.Bounds.Right},{m.Bounds.Bottom},{m.Scale}"));

        public Grid(IReadOnlyList<Area> areas, List<Native.Monitor> monitors, string layout)
        {
            Layout = layout;
            this.monitors = monitors;
            ox = monitors.Min(m => m.Bounds.Left);
            oy = monitors.Min(m => m.Bounds.Top);
            int width = monitors.Max(m => m.Bounds.Right) - ox, height = monitors.Max(m => m.Bounds.Bottom) - oy;
            cell = Math.Max(4, (int)Math.Ceiling(Math.Sqrt((double)width * height / TargetCells)));
            cols = Math.Max(1, (width + cell - 1) / cell);
            rows = Math.Max(1, (height + cell - 1) / cell);
            int n = cols * rows;

            monitorOf = new sbyte[n];
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                {
                    double x = ox + (c + 0.5) * cell, y = oy + (r + 0.5) * cell;
                    monitorOf[r * cols + c] = (sbyte)monitors.FindIndex(m =>
                        x >= m.Bounds.Left && x < m.Bounds.Right && y >= m.Bounds.Top && y < m.Bounds.Bottom);
                }

            var active = areas.Where(a => a.Active && a.Width > 0 && a.Height > 0).ToList();

            // Avoid: every cell an avoid area touches.
            var blocked = new bool[n];
            foreach (var box in Merged(active.Where(a => a.Kind == AreaKind.Avoid)))
            {
                var (c0, c1, r0, r1) = CellsTouching(box.L, box.T, box.R, box.B);
                for (int r = Math.Max(0, r0); r <= Math.Min(rows - 1, r1); r++)
                    for (int c = Math.Max(0, c0); c <= Math.Min(cols - 1, c1); c++)
                        blocked[r * cols + c] = true;
            }
            avoidSum = PrefixSums(blocked, false);

            // Keep-in: cells wholly covered by the keep-in areas together (a cell on the seam of
            // two touching areas counts: its corners and center are each in one of them).
            var keepIn = Merged(active.Where(a => a.Kind == AreaKind.KeepIn));
            hasKeepIn = keepIn.Count > 0;
            var covered = new bool[n];
            foreach (var box in keepIn)
            {
                var (c0, c1, r0, r1) = CellsTouching(box.L, box.T, box.R, box.B);
                for (int r = Math.Max(0, r0); r <= Math.Min(rows - 1, r1); r++)
                    for (int c = Math.Max(0, c0); c <= Math.Min(cols - 1, c1); c++)
                    {
                        int i = r * cols + c;
                        if (covered[i]) continue;
                        double x0 = ox + c * cell + 0.25, x1 = ox + (c + 1) * cell - 0.25, xm = ox + (c + 0.5) * cell;
                        double y0 = oy + r * cell + 0.25, y1 = oy + (r + 1) * cell - 0.25, ym = oy + (r + 0.5) * cell;
                        bool In(double x, double y) => keepIn.Any(k => k.Contains(x, y));
                        covered[i] = In(x0, y0) && In(x1, y0) && In(x0, y1) && In(x1, y1) && In(xm, ym);
                    }
            }
            outsideSum = PrefixSums(covered, true);

            free = new bool[n];
            stamp = new int[n];
            came = new int[n];
            cost = new float[n];
        }

        // The cells a box overlaps (by more than an edge). Can reach outside the grid.
        (int C0, int C1, int R0, int R1) CellsTouching(double l, double t, double r, double b) => (
            (int)Math.Floor((l - ox) / cell), (int)Math.Ceiling((r - ox) / cell) - 1,
            (int)Math.Floor((t - oy) / cell), (int)Math.Ceiling((b - oy) / cell) - 1);

        // Sums with a zero row and column in front: count of `value` cells in [0,r) × [0,c).
        int[] PrefixSums(bool[] cells, bool countFalse)
        {
            var sum = new int[(rows + 1) * (cols + 1)];
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                    sum[(r + 1) * (cols + 1) + c + 1] = (cells[r * cols + c] != countFalse ? 1 : 0)
                        + sum[r * (cols + 1) + c + 1] + sum[(r + 1) * (cols + 1) + c] - sum[r * (cols + 1) + c];
            return sum;
        }

        int Count(int[] sum, int c0, int c1, int r0, int r1) =>
            sum[(r1 + 1) * (cols + 1) + c1 + 1] - sum[r0 * (cols + 1) + c1 + 1] - sum[(r1 + 1) * (cols + 1) + c0] + sum[r0 * (cols + 1) + c0];

        double CenterX(int i) => ox + (i % cols + 0.5) * cell;
        double CenterY(int i) => oy + (i / cols + 0.5) * cell;

        // Half the image's size in px when its center is on cell i (sized for that cell's monitor),
        // plus half a cell: straight legs pass anywhere inside a free cell, not just its center.
        (double Hw, double Hh) HalfSize(int i, double dipW, double dipH)
        {
            double scale = monitors[monitorOf[i]].Scale;
            return ((dipW * scale + cell) / 2, (dipH * scale + cell) / 2);
        }

        bool IsFree(int i, double dipW, double dipH)
        {
            if (monitorOf[i] < 0) return false; // off every monitor
            var (hw, hh) = HalfSize(i, dipW, dipH);
            double x = CenterX(i), y = CenterY(i);
            var (c0, c1, r0, r1) = CellsTouching(x - hw, y - hh, x + hw, y + hh);
            bool outside = c0 < 0 || r0 < 0 || c1 >= cols || r1 >= rows;
            if (hasKeepIn && (outside || Count(outsideSum, c0, c1, r0, r1) > 0)) return false;
            c0 = Math.Max(0, c0); r0 = Math.Max(0, r0);
            c1 = Math.Min(cols - 1, c1); r1 = Math.Min(rows - 1, r1);
            return c0 > c1 || r0 > r1 || Count(avoidSum, c0, c1, r0, r1) == 0;
        }

        int CellAt(double x, double y)
        {
            int c = Math.Clamp((int)Math.Floor((x - ox) / cell), 0, cols - 1);
            int r = Math.Clamp((int)Math.Floor((y - oy) / cell), 0, rows - 1);
            return r * cols + c;
        }

        static readonly (int Dc, int Dr, float Cost)[] Steps =
        {
            (1, 0, 1), (-1, 0, 1), (0, 1, 1), (0, -1, 1),
            (1, 1, 1.41421356f), (1, -1, 1.41421356f), (-1, 1, 1.41421356f), (-1, -1, 1.41421356f),
        };

        // The neighbor of cell i one step away, if it's free; diagonals don't cut corners.
        int Neighbor(int i, int step)
        {
            var (dc, dr, _) = Steps[step];
            int c = i % cols + dc, r = i / cols + dr;
            if (c < 0 || r < 0 || c >= cols || r >= rows) return -1;
            int j = r * cols + c;
            if (!free[j]) return -1;
            if (dc != 0 && dr != 0 && (!free[i / cols * cols + c] || !free[r * cols + i % cols])) return -1;
            return j;
        }

        public List<PathPoint>? PlanRandom(double startX, double startY, double dipW, double dipH,
            List<Native.RECT> workAreas, out string? problem)
        {
            problem = null;
            int n = cols * rows;
            for (int i = 0; i < n; i++) free[i] = IsFree(i, dipW, dipH);

            var route = new List<PathPoint>();
            int start = CellAt(startX, startY);
            double fromX = startX, fromY = startY; // where the first straight leg really starts
            if (!free[start])
            {
                // Inside an avoid area or outside the keep-in areas: first the shortest way out.
                int exit = NearestFree(start);
                if (exit < 0)
                {
                    problem = hasKeepIn ? "it doesn't fit inside any keep-in area" : "there is no room outside the avoid areas";
                    return null;
                }
                route.Add(new PathPoint { X = CenterX(exit), Y = CenterY(exit) });
                start = exit;
                fromX = CenterX(exit);
                fromY = CenterY(exit);
            }

            // Every free cell it can reach, then a random one of those on the chosen monitors.
            var reachable = Reachable(start);
            var targets = reachable.Where(i => FitsWorkArea(i, dipW, dipH, workAreas, whole: true)).ToList();
            if (targets.Count == 0) targets = reachable.Where(i => FitsWorkArea(i, dipW, dipH, workAreas, whole: false)).ToList();
            targets.Remove(start);
            if (targets.Count == 0)
            {
                problem = route.Count > 0 ? null : "it can't reach any free spot on its monitors from where it is";
                return route.Count > 0 ? route : null; // at least get out of the area
            }
            int goal = targets[Random.Shared.Next(targets.Count)];

            var cells = AStar(start, goal);
            if (cells == null)
            {
                problem = "no way found"; // can't happen: the goal was reachable
                return route.Count > 0 ? route : null;
            }
            route.AddRange(Straighten(cells, fromX, fromY).Select(i => new PathPoint { X = CenterX(i), Y = CenterY(i) }));
            return route;
        }

        bool FitsWorkArea(int i, double dipW, double dipH, List<Native.RECT> workAreas, bool whole)
        {
            var (hw, hh) = whole ? HalfSize(i, dipW, dipH) : (0, 0);
            double x = CenterX(i), y = CenterY(i);
            foreach (var w in workAreas)
                if (x - hw >= w.Left && x + hw <= w.Right && y - hh >= w.Top && y + hh <= w.Bottom) return true;
            return false;
        }

        // Breadth-first over all cells (free or not) to the closest free one.
        int NearestFree(int start)
        {
            int gen = ++generation;
            var queue = new Queue<int>();
            queue.Enqueue(start);
            stamp[start] = gen;
            while (queue.Count > 0)
            {
                int i = queue.Dequeue();
                if (free[i]) return i;
                int c = i % cols, r = i / cols;
                foreach (var (dc, dr, _) in Steps)
                {
                    int nc = c + dc, nr = r + dr;
                    if (nc < 0 || nr < 0 || nc >= cols || nr >= rows) continue;
                    int j = nr * cols + nc;
                    if (stamp[j] == gen) continue;
                    stamp[j] = gen;
                    queue.Enqueue(j);
                }
            }
            return -1;
        }

        List<int> Reachable(int start)
        {
            int gen = ++generation;
            var found = new List<int> { start };
            stamp[start] = gen;
            for (int k = 0; k < found.Count; k++)
                for (int s = 0; s < Steps.Length; s++)
                {
                    int j = Neighbor(found[k], s);
                    if (j < 0 || stamp[j] == gen) continue;
                    stamp[j] = gen;
                    found.Add(j);
                }
            return found;
        }

        // A* on the 8-connected grid, with the octile distance as the estimate. Cells start to goal.
        List<int>? AStar(int start, int goal)
        {
            int gen = ++generation; // stamp = gen: seen (cost valid); stamp = -gen: done
            int gc = goal % cols, gr = goal / cols;
            float Estimate(int i)
            {
                int dx = Math.Abs(i % cols - gc), dy = Math.Abs(i / cols - gr);
                return Math.Max(dx, dy) + 0.41421356f * Math.Min(dx, dy);
            }
            var open = new PriorityQueue<int, float>();
            stamp[start] = gen;
            cost[start] = 0;
            came[start] = -1;
            open.Enqueue(start, Estimate(start));
            while (open.TryDequeue(out int i, out _))
            {
                if (stamp[i] == -gen) continue; // already done via a cheaper entry
                if (i == goal)
                {
                    var cells = new List<int>();
                    for (int k = goal; k >= 0; k = came[k]) cells.Add(k);
                    cells.Reverse();
                    return cells;
                }
                stamp[i] = -gen;
                for (int s = 0; s < Steps.Length; s++)
                {
                    int j = Neighbor(i, s);
                    if (j < 0 || stamp[j] == -gen) continue;
                    float c = cost[i] + Steps[s].Cost;
                    if (stamp[j] == gen && c >= cost[j]) continue;
                    stamp[j] = gen;
                    cost[j] = c;
                    came[j] = i;
                    open.Enqueue(j, c + Estimate(j));
                }
            }
            return null;
        }

        // Drops the cells it can walk past in a straight line: what's left are the corners (and the goal).
        // The first leg starts at (fromX, fromY), the image's real position, not its cell's center.
        List<int> Straighten(List<int> cells, double fromX, double fromY)
        {
            var corners = new List<int>();
            int anchor = 0;
            double ax = fromX, ay = fromY;
            while (anchor < cells.Count - 1)
            {
                int next = anchor + 1;
                while (next + 1 < cells.Count && ClearLine(ax, ay, CenterX(cells[next + 1]), CenterY(cells[next + 1]))) next++;
                corners.Add(cells[next]);
                anchor = next;
                ax = CenterX(cells[anchor]);
                ay = CenterY(cells[anchor]);
            }
            return corners;
        }

        // Whether every cell the straight line passes is free (sampled at a quarter cell).
        bool ClearLine(double x0, double y0, double x1, double y1)
        {
            double length = Math.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0));
            int samples = (int)Math.Ceiling(length / (cell / 4.0));
            for (int k = 1; k < samples; k++)
            {
                double t = (double)k / samples;
                if (!free[CellAt(x0 + (x1 - x0) * t, y0 + (y1 - y0) * t)]) return false;
            }
            return true;
        }
    }
}
