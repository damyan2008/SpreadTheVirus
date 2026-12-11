using System;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace OnScreenGifs;

// Shows ImageData in an Image control and advances GIF frames when FrameClock says they are due.
sealed class AnimationPlayer : IDisposable
{
    static readonly long MaxLag = Stopwatch.Frequency / 4;      // 250 ms
    static readonly long RetrySoon = Stopwatch.Frequency / 500; // 2 ms

    readonly Image target;
    readonly ImageData data;
    readonly WriteableBitmap? surface;
    readonly long[] delays; // in Stopwatch ticks
    int current;
    long due;
    bool paused;
    bool disposed;

    // Used by FrameClock (from its own thread).
    public Dispatcher Dispatcher { get; }
    public Action TickAction { get; }
    public volatile bool TickQueued;
    public long DueTimestamp => Volatile.Read(ref due);

    public AnimationPlayer(Image target, ImageData data)
    {
        this.target = target;
        this.data = data;
        Dispatcher = target.Dispatcher;
        TickAction = Tick;
        delays = Array.ConvertAll(data.Delays, d => (long)(d.TotalSeconds * Stopwatch.Frequency));

        if (data.Stream is { } stream)
        {
            surface = new WriteableBitmap(stream.Width, stream.Height, 96, 96, PixelFormats.Pbgra32, null);
            stream.CopyTo(surface);
            current = stream.ReadyIndex;
            stream.RequestNext(); // start decoding frame 1 right away
            target.Source = surface;
        }
        else if (data.Frames != null)
        {
            surface = new WriteableBitmap(data.FrameWidth, data.FrameHeight, 96, 96, PixelFormats.Pbgra32, null);
            target.Source = surface;
            ShowCachedFrame(0, fullCopy: true);
        }
        else
        {
            target.Source = data.Still;
        }

        SetDue(Stopwatch.GetTimestamp() + delays[current]);
        if (data.IsAnimated) FrameClock.Add(this);
    }

    public bool Paused
    {
        get => paused;
        set
        {
            if (paused == value || disposed || !data.IsAnimated) return;
            paused = value;
            if (paused)
            {
                FrameClock.Remove(this);
            }
            else
            {
                SetDue(Stopwatch.GetTimestamp() + delays[current]);
                FrameClock.Add(this);
            }
        }
    }

    void SetDue(long timestamp) => Volatile.Write(ref due, timestamp);

    void Tick()
    {
        TickQueued = false;
        if (disposed || paused) return;
        long now = Stopwatch.GetTimestamp();
        long next = due;

        if (data.Stream is { } stream)
        {
            if (!stream.Ready)
            {
                // The decoder is running behind: check again very soon and show the frame once it's ready.
                SetDue(now + RetrySoon);
                FrameClock.Notify();
                return;
            }
            stream.CopyTo(surface!);
            current = stream.ReadyIndex;
            stream.RequestNext();
            next += delays[current];
            if (now - next > MaxLag) next = now + delays[current];
        }
        else
        {
            int count = data.Frames!.Length;
            int index = current;
            while (now >= next)
            {
                index = (index + 1) % count;
                next += delays[index];
                if (now - next > MaxLag) // e.g. the PC was asleep: resync instead of fast-forwarding
                {
                    next = now + delays[index];
                    break;
                }
            }
            if (index != current)
            {
                // Only the change from the previous frame needs copying, unless frames were skipped.
                ShowCachedFrame(index, fullCopy: index != (current + 1) % count);
            }
        }

        SetDue(next);
        FrameClock.Notify();
    }

    // Copies a pre-decoded frame into the shared bitmap: only the area that changed since the
    // previous frame, or everything when frames were skipped.
    void ShowCachedFrame(int index, bool fullCopy)
    {
        var rect = fullCopy
            ? new Int32Rect(0, 0, data.FrameWidth, data.FrameHeight)
            : data.FrameChanges![index];
        if (rect.Width > 0 && rect.Height > 0)
            surface!.WritePixels(rect, data.Frames![index], data.FrameWidth * 4, rect.X, rect.Y);
        current = index;
    }

    public void Dispose()
    {
        disposed = true;
        FrameClock.Remove(this);
    }
}
