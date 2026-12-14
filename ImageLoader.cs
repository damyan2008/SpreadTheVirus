using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OnScreenGifs;

sealed class LoadOptions
{
    // How wide the image will be on screen, in physical pixels.
    public double DisplayWidthPx { get; init; }
    // "Sharp pixels" mode: always decode at the original size.
    public bool Pixelated { get; init; }
    // How many bytes of pre-decoded frames this GIF is allowed to use.
    public long CacheBudgetBytes { get; init; }
}

sealed class ImageData : IDisposable
{
    public required int NativeWidth { get; init; }
    public required int NativeHeight { get; init; }
    // The width the loader aimed for (decides whether a resize needs a re-decode).
    public required int TargetWidth { get; init; }
    // The width actually decoded (streamed GIFs are always decoded at full size).
    public required int DecodedWidth { get; init; }
    public required TimeSpan[] Delays { get; init; }

    // Exactly one of these is set:
    //  - Still: a single image.
    //  - Frames: every frame decoded up front, as raw premultiplied BGRA pixels. They are copied
    //    into one shared bitmap when shown, so WPF never keeps extra copies of them.
    //    FrameChanges[i] is the area that differs from frame i-1 (frame 0: everything).
    //  - Stream: frames decoded on the fly.
    public BitmapSource? Still { get; init; }
    public uint[][]? Frames { get; init; }
    public Int32Rect[]? FrameChanges { get; init; }
    public GifStream? Stream { get; init; }

    // Pixel size of Frames.
    public int FrameWidth { get; init; }
    public int FrameHeight { get; init; }

    public long CachedBytes { get; init; }
    public bool IsAnimated => Delays.Length > 1;

    public string Describe()
    {
        string scale = DecodedWidth < NativeWidth ? $", decoded at {DecodedWidth}/{NativeWidth} px" : "";
        if (Stream != null) return $"streamed, {Delays.Length} frames{scale}";
        if (IsAnimated) return $"cached {CachedBytes / (1024.0 * 1024):0.#} MB, {Delays.Length} frames{scale}";
        return $"image{scale}";
    }

    public void Dispose() => Stream?.Dispose();
}

// Loads images. Safe to call from a background thread: everything it returns is frozen.
static class ImageLoader
{
    static readonly string[] Extensions = { ".gif", ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".ico" };

    public const string DialogFilter = "Images|*.gif;*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.ico";

    public static bool IsSupported(string path) =>
        Array.IndexOf(Extensions, Path.GetExtension(path).ToLowerInvariant()) >= 0;

    public static ImageData Load(string path, LoadOptions options)
    {
        // Read into memory so the file is never locked (it can be replaced or deleted while shown).
        byte[] bytes = File.ReadAllBytes(path);
        return Path.GetExtension(path).Equals(".gif", StringComparison.OrdinalIgnoreCase)
            ? LoadGif(bytes, options)
            : LoadStatic(bytes, options);
    }

    // A small preview (the first frame of a GIF) that fits in a maxPx × maxPx square, plus the
    // image's real size.
    public static (BitmapSource Image, int Width, int Height) LoadThumbnail(string path, int maxPx)
    {
        byte[] bytes = File.ReadAllBytes(path);
        if (Path.GetExtension(path).Equals(".gif", StringComparison.OrdinalIgnoreCase))
        {
            var gif = GifFile.Parse(bytes);
            var renderer = new GifRenderer(gif);
            renderer.RenderNext();
            var (w, h) = FitInside(gif.Width, gif.Height, maxPx);
            uint[] pixels = w < gif.Width
                ? new AreaScaler(gif.Width, gif.Height, w, h).Scale(renderer.Canvas)
                : renderer.Canvas;
            var thumb = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, pixels, w * 4);
            thumb.Freeze();
            return (thumb, gif.Width, gif.Height);
        }

        var header = BitmapFrame.Create(new MemoryStream(bytes), BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        int nativeWidth = header.PixelWidth, nativeHeight = header.PixelHeight;
        var (tw, th) = FitInside(nativeWidth, nativeHeight, maxPx);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = new MemoryStream(bytes);
        if (tw < nativeWidth) bmp.DecodePixelWidth = tw;
        if (th < nativeHeight) bmp.DecodePixelHeight = th;
        bmp.EndInit();
        bmp.Freeze();
        return (bmp, nativeWidth, nativeHeight);
    }

    static (int, int) FitInside(int width, int height, int maxPx)
    {
        double scale = Math.Min(1.0, (double)maxPx / Math.Max(width, height));
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    // Decode at full size unless the image is shown at less than half its size. Then shrink it
    // once with a high-quality filter (sharper than scaling every frame, and far less memory),
    // with 25% headroom so small resizes don't need a re-decode.
    public static int ChooseDecodeWidth(int nativeWidth, double displayWidthPx, bool pixelated)
    {
        if (pixelated || displayWidthPx <= 0 || displayWidthPx * 2 >= nativeWidth) return nativeWidth;
        return Math.Clamp((int)Math.Ceiling(displayWidthPx * 1.25), 1, nativeWidth);
    }

    public static bool ShouldRedecode(ImageData data, double displayWidthPx, bool pixelated)
    {
        int want = ChooseDecodeWidth(data.NativeWidth, displayWidthPx, pixelated);
        return want > data.TargetWidth          // needs more detail than it has
            || want < data.TargetWidth * 0.6;   // could save a lot of memory
    }

    static ImageData LoadStatic(byte[] bytes, LoadOptions options)
    {
        var header = BitmapFrame.Create(new MemoryStream(bytes), BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        int nativeWidth = header.PixelWidth, nativeHeight = header.PixelHeight;
        int decodeWidth = ChooseDecodeWidth(nativeWidth, options.DisplayWidthPx, options.Pixelated);

        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = new MemoryStream(bytes);
        if (decodeWidth < nativeWidth) bmp.DecodePixelWidth = decodeWidth;
        bmp.EndInit();
        bmp.Freeze();

        return new ImageData
        {
            NativeWidth = nativeWidth,
            NativeHeight = nativeHeight,
            TargetWidth = decodeWidth,
            DecodedWidth = bmp.PixelWidth,
            Delays = new[] { TimeSpan.Zero },
            Still = bmp,
            CachedBytes = (long)bmp.PixelWidth * bmp.PixelHeight * 4,
        };
    }

    static ImageData LoadGif(byte[] bytes, LoadOptions options)
    {
        var gif = GifFile.Parse(bytes);
        int count = gif.Frames.Count;
        var delays = new TimeSpan[count];
        for (int i = 0; i < count; i++) delays[i] = gif.Frames[i].Delay;

        int nativeWidth = gif.Width, nativeHeight = gif.Height;
        int width = ChooseDecodeWidth(nativeWidth, options.DisplayWidthPx, options.Pixelated);
        int height = Math.Max(1, (int)Math.Round(nativeHeight * (double)width / nativeWidth));
        long allFramesBytes = (long)width * height * 4 * count;

        if (count > 1 && allFramesBytes > options.CacheBudgetBytes)
        {
            // Too big to keep every frame: keep the compressed file, decode one frame ahead in the
            // background, shrunk by a whole-number factor that keeps it at least `width` wide.
            var stream = new GifStream(gif, Math.Max(1, nativeWidth / width));
            return new ImageData
            {
                NativeWidth = nativeWidth, NativeHeight = nativeHeight,
                TargetWidth = width, DecodedWidth = stream.Width,
                Delays = delays, Stream = stream, CachedBytes = 0,
            };
        }

        // Small enough: decode every frame now. Playback then costs almost no CPU.
        var renderer = new GifRenderer(gif);
        var scaler = width < nativeWidth ? new AreaScaler(nativeWidth, nativeHeight, width, height) : null;
        var frames = new uint[count][];
        var changes = new Int32Rect[count];
        for (int i = 0; i < count; i++)
        {
            renderer.RenderNext();
            frames[i] = scaler != null ? scaler.Scale(renderer.Canvas) : (uint[])renderer.Canvas.Clone();
            changes[i] = scaler != null ? scaler.MapRect(renderer.Dirty) : renderer.Dirty;
        }

        if (count == 1)
        {
            var still = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, frames[0], width * 4);
            still.Freeze();
            return new ImageData
            {
                NativeWidth = nativeWidth, NativeHeight = nativeHeight,
                TargetWidth = width, DecodedWidth = width,
                Delays = delays, Still = still, CachedBytes = allFramesBytes,
            };
        }

        return new ImageData
        {
            NativeWidth = nativeWidth, NativeHeight = nativeHeight,
            TargetWidth = width, DecodedWidth = width,
            Delays = delays, Frames = frames, FrameChanges = changes,
            FrameWidth = width, FrameHeight = height, CachedBytes = allFramesBytes,
        };
    }
}
