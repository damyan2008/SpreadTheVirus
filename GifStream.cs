using System;
using System.Threading;
using System.Windows;
using System.Windows.Media.Imaging;

namespace OnScreenGifs;

// Plays a large GIF without keeping its frames in memory. Only the compressed file and one
// canvas are held. A background thread decodes the next frame while the current one is on
// screen, so it is ready in time.
//
// If the GIF is shown much smaller than its real size, the background thread also shrinks each
// frame by an integer factor (exact averaging of k×k pixel blocks, only where the frame changed).
// The graphics card then scales by less than 2×, which cheap linear filtering handles cleanly.
//
// Handshake: when Ready is true, the output holds frame ReadyIndex and the decode thread is idle.
// The UI thread copies the changed area (CopyTo), then calls RequestNext, which hands it back.
sealed class GifStream : IDisposable
{
    readonly GifRenderer renderer;
    readonly int factor;
    readonly uint[] output;
    readonly AutoResetEvent wake = new(false);
    Int32Rect dirty;
    Thread? thread;
    volatile bool ready;
    volatile bool disposed;

    public int Width { get; }
    public int Height { get; }
    public bool Ready => ready;
    public int ReadyIndex => renderer.CurrentIndex;

    public GifStream(GifFile file, int downscaleFactor)
    {
        renderer = new GifRenderer(file);
        factor = Math.Max(1, downscaleFactor);
        Width = (renderer.Width + factor - 1) / factor;
        Height = (renderer.Height + factor - 1) / factor;
        output = factor == 1 ? renderer.Canvas : new uint[Width * Height];
        RenderNext();
        ready = true;
    }

    // Copies only the part of the frame that changed.
    public void CopyTo(WriteableBitmap target)
    {
        if (dirty.Width == 0 || dirty.Height == 0) return;
        target.WritePixels(dirty, output, Width * 4, dirty.X, dirty.Y);
    }

    public void RequestNext()
    {
        ready = false;
        if (thread == null)
        {
            thread = new Thread(Run) { IsBackground = true, Name = "GifDecode" };
            thread.Start();
        }
        else
        {
            wake.Set();
        }
    }

    void RenderNext()
    {
        renderer.RenderNext();
        dirty = factor == 1 ? renderer.Dirty : Downsample(renderer.Dirty);
    }

    // Averages each factor×factor block of the canvas inside `changed` into one output pixel.
    // The canvas is premultiplied, so plain averaging keeps transparent edges clean.
    Int32Rect Downsample(Int32Rect changed)
    {
        if (changed.Width == 0 || changed.Height == 0) return changed;
        uint[] src = renderer.Canvas;
        int srcWidth = renderer.Width, srcHeight = renderer.Height, k = factor;
        int x0 = changed.X / k, y0 = changed.Y / k;
        int x1 = Math.Min(Width, (changed.X + changed.Width + k - 1) / k);
        int y1 = Math.Min(Height, (changed.Y + changed.Height + k - 1) / k);

        for (int dy = y0; dy < y1; dy++)
        {
            int sy0 = dy * k, sy1 = Math.Min(srcHeight, sy0 + k);
            for (int dx = x0; dx < x1; dx++)
            {
                int sx0 = dx * k, sx1 = Math.Min(srcWidth, sx0 + k);
                uint b = 0, g = 0, r = 0, a = 0;
                for (int sy = sy0; sy < sy1; sy++)
                {
                    int row = sy * srcWidth;
                    for (int sx = sx0; sx < sx1; sx++)
                    {
                        uint p = src[row + sx];
                        b += p & 0xFF;
                        g += p >> 8 & 0xFF;
                        r += p >> 16 & 0xFF;
                        a += p >> 24;
                    }
                }
                uint n = (uint)((sy1 - sy0) * (sx1 - sx0)), half = n / 2;
                output[dy * Width + dx] = (a + half) / n << 24 | (r + half) / n << 16 | (g + half) / n << 8 | (b + half) / n;
            }
        }
        return new Int32Rect(x0, y0, x1 - x0, y1 - y0);
    }

    void Run()
    {
        while (!disposed)
        {
            try
            {
                RenderNext();
            }
            catch (Exception ex)
            {
                if (!disposed) Console.WriteLine($"GIF decoding stopped: {ex.Message}");
                return;
            }
            ready = true;
            wake.WaitOne();
        }
    }

    public void Dispose()
    {
        disposed = true;
        wake.Set();
        thread?.Join(3000);
        wake.Dispose();
    }
}
