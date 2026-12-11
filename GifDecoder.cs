using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OnScreenGifs;

sealed class GifFrameInfo
{
    public int X, Y, Width, Height;
    public uint[]? LocalPalette;
    public bool Interlaced;
    public int TransparentIndex = -1;
    public int Disposal;          // 0/1 keep, 2 clear to transparent, 3 restore previous
    public TimeSpan Delay;
    public int DataOffset;        // first LZW sub-block
    public int MinCodeSize;
}

// A parsed GIF file. Only the frame layout is read here; pixel data stays compressed
// in Data until GifRenderer decodes it.
sealed class GifFile
{
    public required byte[] Data { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required uint[]? GlobalPalette { get; init; }
    public required List<GifFrameInfo> Frames { get; init; }

    public static GifFile Parse(byte[] d)
    {
        if (d.Length < 13 || d[0] != 'G' || d[1] != 'I' || d[2] != 'F')
            throw new InvalidDataException("Not a GIF file.");

        int width = d[6] | d[7] << 8;
        int height = d[8] | d[9] << 8;
        byte flags = d[10];
        int pos = 13;
        uint[]? globalPalette = null;
        if ((flags & 0x80) != 0)
        {
            int n = 2 << (flags & 7);
            globalPalette = ReadPalette(d, pos, n);
            pos += 3 * n;
        }

        var frames = new List<GifFrameInfo>();
        int delay = 0, disposal = 0, transparent = -1;
        try
        {
            while (pos < d.Length)
            {
                byte block = d[pos++];
                if (block == 0x3B) break; // trailer
                if (block == 0x21)        // extension
                {
                    byte label = d[pos++];
                    if (label == 0xF9 && d[pos] >= 4) // graphic control extension
                    {
                        byte packed = d[pos + 1];
                        delay = d[pos + 2] | d[pos + 3] << 8;
                        disposal = (packed >> 2) & 7;
                        transparent = (packed & 1) != 0 ? d[pos + 4] : -1;
                    }
                    pos = SkipSubBlocks(d, pos);
                    continue;
                }
                if (block != 0x2C) break; // unknown block: stop, keep what we have

                var frame = new GifFrameInfo
                {
                    X = d[pos] | d[pos + 1] << 8,
                    Y = d[pos + 2] | d[pos + 3] << 8,
                    Width = d[pos + 4] | d[pos + 5] << 8,
                    Height = d[pos + 6] | d[pos + 7] << 8,
                    Interlaced = (d[pos + 8] & 0x40) != 0,
                    TransparentIndex = transparent,
                    Disposal = disposal,
                    // Browsers treat very small delays as 100 ms; do the same.
                    Delay = TimeSpan.FromMilliseconds(delay < 2 ? 100 : delay * 10),
                };
                byte localFlags = d[pos + 8];
                pos += 9;
                if ((localFlags & 0x80) != 0)
                {
                    int n = 2 << (localFlags & 7);
                    frame.LocalPalette = ReadPalette(d, pos, n);
                    pos += 3 * n;
                }
                frame.MinCodeSize = d[pos++];
                frame.DataOffset = pos;
                pos = SkipSubBlocks(d, pos);
                frames.Add(frame);
                delay = 0; disposal = 0; transparent = -1;
            }
        }
        catch (IndexOutOfRangeException)
        {
            // Truncated file: play the frames that were complete.
            if (frames.Count > 0 && frames[^1].DataOffset >= d.Length) frames.RemoveAt(frames.Count - 1);
        }

        if (frames.Count == 0) throw new InvalidDataException("GIF has no frames.");
        foreach (var f in frames)
        {
            f.MinCodeSize = Math.Clamp(f.MinCodeSize, 2, 11);
            if (width == 0 || height == 0) // broken header: size the canvas to fit the frames
            {
                width = Math.Max(width, f.X + f.Width);
                height = Math.Max(height, f.Y + f.Height);
            }
        }
        width = Math.Max(width, 1);
        height = Math.Max(height, 1);
        return new GifFile { Data = d, Width = width, Height = height, GlobalPalette = globalPalette, Frames = frames };
    }

    static uint[] ReadPalette(byte[] d, int pos, int count)
    {
        var palette = new uint[256]; // always 256 so any index is safe; unused entries are opaque black
        for (int i = 0; i < 256; i++) palette[i] = 0xFF000000;
        for (int i = 0; i < count; i++, pos += 3)
            palette[i] = 0xFF000000u | (uint)d[pos] << 16 | (uint)d[pos + 1] << 8 | d[pos + 2];
        return palette;
    }

    static int SkipSubBlocks(byte[] d, int pos)
    {
        while (d[pos] != 0) pos += d[pos] + 1;
        return pos + 1;
    }
}

// Composites GIF frames, in order, onto a BGRA canvas. GIF pixels are either fully opaque or
// fully transparent (stored as 0), so the canvas is valid premultiplied BGRA (Pbgra32).
// After each RenderNext, Dirty is the part of the canvas that changed.
// Not thread-safe: one thread at a time.
sealed class GifRenderer
{
    const int MaxCodes = 4096;

    readonly GifFile gif;
    readonly short[] prefix = new short[MaxCodes];
    readonly byte[] suffix = new byte[MaxCodes];
    readonly short[] lengths = new short[MaxCodes];
    readonly byte[] stack = new byte[MaxCodes + 1];
    readonly byte[] indices;
    uint[]? saved; // canvas copy for "restore previous" disposal
    GifFrameInfo? previous;
    Int32Rect previousRect;

    public int Width => gif.Width;
    public int Height => gif.Height;
    public int FrameCount => gif.Frames.Count;
    public uint[] Canvas { get; }
    public int CurrentIndex { get; private set; } = -1;
    public Int32Rect Dirty { get; private set; }

    public GifRenderer(GifFile gif)
    {
        this.gif = gif;
        Canvas = new uint[gif.Width * gif.Height];
        int largest = 0;
        foreach (var f in gif.Frames) largest = Math.Max(largest, f.Width * f.Height);
        indices = new byte[Math.Max(1, largest)];
    }

    public void RenderNext()
    {
        int index = (CurrentIndex + 1) % FrameCount;
        var dirty = Int32Rect.Empty;

        if (index == 0)
        {
            // (Re)start: browsers begin each loop from an empty canvas.
            Array.Clear(Canvas);
            previous = null;
            dirty = new Int32Rect(0, 0, Width, Height);
        }
        else if (previous != null)
        {
            if (previous.Disposal == 2)
            {
                FillRect(previousRect, 0);
                dirty = Union(dirty, previousRect);
            }
            else if (previous.Disposal == 3 && saved != null)
            {
                CopyRect(saved, Canvas, previousRect);
                dirty = Union(dirty, previousRect);
            }
        }

        var frame = gif.Frames[index];
        var rect = Clip(frame);
        if (frame.Disposal == 3)
        {
            saved ??= new uint[Canvas.Length];
            CopyRect(Canvas, saved, rect);
        }

        if (rect.Width > 0 && rect.Height > 0)
        {
            int count = frame.Width * frame.Height;
            int fill = frame.TransparentIndex >= 0 ? frame.TransparentIndex : 0;
            DecodeLzw(frame.DataOffset, frame.MinCodeSize, count, (byte)fill);
            Draw(frame, rect);
            dirty = Union(dirty, rect);
        }

        previous = frame;
        previousRect = rect;
        CurrentIndex = index;
        Dirty = dirty;
    }

    void Draw(GifFrameInfo frame, Int32Rect rect)
    {
        uint[] palette = frame.LocalPalette ?? gif.GlobalPalette ?? GrayPalette;
        int transparent = frame.TransparentIndex;
        int w = frame.Width;
        int pass = 0, row = 0;
        for (int i = 0; i < frame.Height; i++)
        {
            int y = i;
            if (frame.Interlaced)
            {
                // Interlaced rows arrive in 4 passes: every 8th from 0, every 8th from 4, every 4th from 2, every 2nd from 1.
                y = row;
                row += pass switch { 0 => 8, 1 => 8, 2 => 4, _ => 2 };
                while (row >= frame.Height && pass < 3)
                {
                    pass++;
                    row = pass switch { 1 => 4, 2 => 2, _ => 1 };
                }
            }

            int canvasY = frame.Y + y;
            if (canvasY < rect.Y || canvasY >= rect.Y + rect.Height) continue;
            CopyRow(i * w + (rect.X - frame.X), canvasY * Width + rect.X, rect.Width, palette, transparent);
        }
    }

    // Hot loop, so it uses pointers. Safe because: the clipped rect lies inside both the frame
    // (indices) and the canvas, and palettes always have 256 entries.
    unsafe void CopyRow(int src, int dst, int count, uint[] palette, int transparent)
    {
        fixed (byte* indexPtr = indices)
        fixed (uint* canvasPtr = Canvas, palettePtr = palette)
        {
            byte* from = indexPtr + src;
            uint* to = canvasPtr + dst;
            if (transparent < 0)
            {
                for (int x = 0; x < count; x++) to[x] = palettePtr[from[x]];
            }
            else
            {
                for (int x = 0; x < count; x++)
                {
                    byte index = from[x];
                    if (index != transparent) to[x] = palettePtr[index];
                }
            }
        }
    }

    // Standard GIF LZW decoder. Corrupt or short data leaves the remaining pixels as `fill`.
    // Hot loop, so it uses pointers. Every code is below 4096 (codes are at most 12 bits) and
    // checked against `available`, and each string is written only after checking it fits in
    // pixelCount, so all accesses stay in bounds.
    unsafe void DecodeLzw(int pos, int minCodeSize, int pixelCount, byte fill)
    {
        fixed (byte* data = gif.Data, indices = this.indices, suffix = this.suffix, stack = this.stack)
        fixed (short* prefix = this.prefix, lengths = this.lengths)
        {
            DecodeLzw(data, gif.Data.Length, indices, suffix, stack, prefix, lengths, pos, minCodeSize, pixelCount, fill);
        }
    }

    static unsafe void DecodeLzw(byte* data, int dataLength, byte* indices, byte* suffix, byte* stack,
        short* prefix, short* lengths, int pos, int minCodeSize, int pixelCount, byte fill)
    {
        int clear = 1 << minCodeSize, endOfInfo = clear + 1;
        int codeSize = minCodeSize + 1, codeMask = (1 << codeSize) - 1;
        int available = clear + 2, oldCode = -1;
        byte first = 0;
        int bits = 0, datum = 0, blockRemaining = 0, outPos = 0;

        for (int c = 0; c < clear; c++) { prefix[c] = -1; suffix[c] = (byte)c; lengths[c] = 1; }

        while (outPos < pixelCount)
        {
            while (bits < codeSize)
            {
                if (blockRemaining == 0)
                {
                    if (pos >= dataLength) goto Done;
                    blockRemaining = data[pos++];
                    if (blockRemaining == 0) goto Done;
                }
                if (pos >= dataLength) goto Done;
                datum |= data[pos++] << bits;
                bits += 8;
                blockRemaining--;
            }

            int code = datum & codeMask;
            datum >>= codeSize;
            bits -= codeSize;

            if (code == clear)
            {
                codeSize = minCodeSize + 1;
                codeMask = (1 << codeSize) - 1;
                available = clear + 2;
                oldCode = -1;
                continue;
            }
            if (code == endOfInfo) break;

            if (oldCode == -1)
            {
                if (code >= clear) break; // corrupt
                indices[outPos++] = suffix[code];
                oldCode = code;
                first = (byte)code;
                continue;
            }

            if (code > available) break; // corrupt

            // Write the code's string straight into the output, last byte first, by walking the
            // prefix chain (its length is known, so no temporary stack is needed).
            bool repeat = code == available; // "KwKwK" case: string(oldCode) + its own first byte
            int stringCode = repeat ? oldCode : code;
            int length = lengths[stringCode] + (repeat ? 1 : 0);
            int end = outPos + length;
            if (end > pixelCount)
            {
                // Rare (only with corrupt data): the string runs past the frame, so clip it.
                if (repeat) stack[0] = first;
                int top = repeat ? 1 : 0;
                for (int c = stringCode; ; c = prefix[c]) { stack[top++] = suffix[c]; if (c < clear) break; }
                while (top > 0 && outPos < pixelCount) indices[outPos++] = stack[--top];
                break;
            }

            int p = end - 1;
            if (repeat) indices[p--] = first;
            int s = stringCode;
            while (s > clear)
            {
                indices[p--] = suffix[s];
                s = prefix[s];
            }
            indices[p] = (byte)s;
            first = (byte)s;
            outPos = end;

            if (available < MaxCodes)
            {
                prefix[available] = (short)oldCode;
                suffix[available] = first;
                lengths[available] = (short)(lengths[oldCode] + 1);
                available++;
                if ((available & codeMask) == 0 && available < MaxCodes)
                {
                    codeSize++;
                    codeMask = (1 << codeSize) - 1;
                }
            }
            oldCode = code;
        }

    Done:
        for (; outPos < pixelCount; outPos++) indices[outPos] = fill;
    }

    Int32Rect Clip(GifFrameInfo f)
    {
        int x0 = Math.Clamp(f.X, 0, Width), y0 = Math.Clamp(f.Y, 0, Height);
        int x1 = Math.Clamp(f.X + f.Width, 0, Width), y1 = Math.Clamp(f.Y + f.Height, 0, Height);
        return new Int32Rect(x0, y0, x1 - x0, y1 - y0);
    }

    void FillRect(Int32Rect r, uint value)
    {
        for (int y = r.Y; y < r.Y + r.Height; y++)
            Array.Fill(Canvas, value, y * Width + r.X, r.Width);
    }

    void CopyRect(uint[] from, uint[] to, Int32Rect r)
    {
        for (int y = r.Y; y < r.Y + r.Height; y++)
            Array.Copy(from, y * Width + r.X, to, y * Width + r.X, r.Width);
    }

    static Int32Rect Union(Int32Rect a, Int32Rect b)
    {
        if (a.Width == 0 || a.Height == 0) return b;
        if (b.Width == 0 || b.Height == 0) return a;
        int x0 = Math.Min(a.X, b.X), y0 = Math.Min(a.Y, b.Y);
        int x1 = Math.Max(a.X + a.Width, b.X + b.Width), y1 = Math.Max(a.Y + a.Height, b.Y + b.Height);
        return new Int32Rect(x0, y0, x1 - x0, y1 - y0);
    }

    static readonly uint[] GrayPalette = BuildGrayPalette();

    static uint[] BuildGrayPalette()
    {
        var p = new uint[256];
        for (uint i = 0; i < 256; i++) p[i] = 0xFF000000u | i << 16 | i << 8 | i;
        return p;
    }
}

// High-quality downscaling by area averaging: each output pixel is the exact average of the
// source pixels it covers. Works on premultiplied BGRA, so transparent edges stay clean.
sealed class AreaScaler
{
    readonly int srcWidth, srcHeight, dstWidth, dstHeight;
    readonly (int start, float[] weights)[] columns, rows;
    readonly float[] temp;

    public AreaScaler(int srcWidth, int srcHeight, int dstWidth, int dstHeight)
    {
        this.srcWidth = srcWidth;
        this.srcHeight = srcHeight;
        this.dstWidth = dstWidth;
        this.dstHeight = dstHeight;
        columns = Weights(srcWidth, dstWidth);
        rows = Weights(srcHeight, dstHeight);
        temp = new float[dstWidth * srcHeight * 4];
    }

    // The output area affected by a changed source area.
    public Int32Rect MapRect(Int32Rect r)
    {
        if (r.Width == 0 || r.Height == 0) return r;
        double sx = (double)dstWidth / srcWidth, sy = (double)dstHeight / srcHeight;
        int x0 = Math.Max(0, (int)Math.Floor(r.X * sx)), y0 = Math.Max(0, (int)Math.Floor(r.Y * sy));
        int x1 = Math.Min(dstWidth, (int)Math.Ceiling((r.X + r.Width) * sx));
        int y1 = Math.Min(dstHeight, (int)Math.Ceiling((r.Y + r.Height) * sy));
        return new Int32Rect(x0, y0, x1 - x0, y1 - y0);
    }

    public uint[] Scale(uint[] src)
    {
        var output = new uint[dstWidth * dstHeight];
        // Horizontal pass: srcWidth x srcHeight -> dstWidth x srcHeight.
        for (int y = 0; y < srcHeight; y++)
        {
            int rowStart = y * srcWidth;
            for (int x = 0; x < dstWidth; x++)
            {
                var (start, weights) = columns[x];
                float b = 0, g = 0, r = 0, a = 0;
                for (int k = 0; k < weights.Length; k++)
                {
                    uint p = src[rowStart + start + k];
                    float w = weights[k];
                    b += (p & 0xFF) * w;
                    g += (p >> 8 & 0xFF) * w;
                    r += (p >> 16 & 0xFF) * w;
                    a += (p >> 24) * w;
                }
                int t = (y * dstWidth + x) * 4;
                temp[t] = b; temp[t + 1] = g; temp[t + 2] = r; temp[t + 3] = a;
            }
        }

        // Vertical pass: dstWidth x srcHeight -> dstWidth x dstHeight.
        for (int y = 0; y < dstHeight; y++)
        {
            var (start, weights) = rows[y];
            for (int x = 0; x < dstWidth; x++)
            {
                float b = 0, g = 0, r = 0, a = 0;
                for (int k = 0; k < weights.Length; k++)
                {
                    int t = ((start + k) * dstWidth + x) * 4;
                    float w = weights[k];
                    b += temp[t] * w; g += temp[t + 1] * w; r += temp[t + 2] * w; a += temp[t + 3] * w;
                }
                output[y * dstWidth + x] = (uint)ToByte(a) << 24 | (uint)ToByte(r) << 16 | (uint)ToByte(g) << 8 | ToByte(b);
            }
        }

        return output;
    }

    static byte ToByte(float v) => (byte)Math.Clamp((int)(v + 0.5f), 0, 255);

    static (int, float[])[] Weights(int srcLength, int dstLength)
    {
        var result = new (int, float[])[dstLength];
        double scale = (double)srcLength / dstLength;
        for (int d = 0; d < dstLength; d++)
        {
            double s0 = d * scale, s1 = Math.Min(srcLength, s0 + scale);
            int i0 = (int)Math.Floor(s0), i1 = Math.Min(srcLength, (int)Math.Ceiling(s1));
            var weights = new float[Math.Max(1, i1 - i0)];
            for (int i = i0; i < i1; i++)
                weights[i - i0] = (float)((Math.Min(i + 1, s1) - Math.Max(i, s0)) / scale);
            result[d] = (i0, weights);
        }
        return result;
    }
}
