#nullable enable
using System;
using System.Runtime.InteropServices;

namespace FlyPhotos.Services;

/// <summary>A crop box in image pixels.</summary>
internal readonly record struct CropBox(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
}

/// <summary>The part of the crop box being dragged. Corners are two edges combined.</summary>
[Flags]
internal enum CropHandle { None = 0, Left = 1, Right = 2, Top = 4, Bottom = 8, Move = 16 }

/// <summary>Pure crop maths: no UI and no files.</summary>
internal static class CropGeometry
{
    /// <summary>The largest box of the given width/height ratio, centred. A ratio of 0 means the whole image.</summary>
    public static CropBox Largest(double imageWidth, double imageHeight, double ratio)
    {
        if (ratio <= 0) return new CropBox(0, 0, imageWidth, imageHeight);
        var width = Math.Min(imageWidth, imageHeight * ratio);
        var height = width / ratio;
        return new CropBox((imageWidth - width) / 2, (imageHeight - height) / 2, width, height);
    }

    /// <summary>
    /// The box after dragging <paramref name="handle"/>. For Move, (x, y) is the distance moved since the drag
    /// started; for edges and corners it is the pointer's position in the image.
    /// </summary>
    public static CropBox Drag(CropBox start, CropHandle handle, double x, double y,
        double imageWidth, double imageHeight, double ratio, double minSize)
    {
        if (handle == CropHandle.Move)
            return start with
            {
                X = Math.Clamp(start.X + x, 0, Math.Max(0, imageWidth - start.Width)),
                Y = Math.Clamp(start.Y + y, 0, Math.Max(0, imageHeight - start.Height))
            };

        var left = handle.HasFlag(CropHandle.Left);
        var right = handle.HasFlag(CropHandle.Right);
        var top = handle.HasFlag(CropHandle.Top);
        var bottom = handle.HasFlag(CropHandle.Bottom);
        x = Math.Clamp(x, 0, imageWidth);
        y = Math.Clamp(y, 0, imageHeight);

        if (ratio <= 0)
        {
            double l = start.X, t = start.Y, r = start.Right, b = start.Bottom;
            if (left) l = Math.Max(0, Math.Min(x, r - minSize));
            if (right) r = Math.Min(imageWidth, Math.Max(x, l + minSize));
            if (top) t = Math.Max(0, Math.Min(y, b - minSize));
            if (bottom) b = Math.Min(imageHeight, Math.Max(y, t + minSize));
            return new CropBox(l, t, r - l, b - t);
        }

        // Locked ratio: the opposite edge or corner stays put.
        var anchorX = left ? start.Right : start.X;
        var anchorY = top ? start.Bottom : start.Y;
        var centreX = start.X + start.Width / 2;
        var centreY = start.Y + start.Height / 2;
        var horizontal = left || right;
        var vertical = top || bottom;

        var maxWidth = horizontal
            ? (left ? anchorX : imageWidth - anchorX)
            : 2 * Math.Min(centreX, imageWidth - centreX);
        var maxHeight = vertical
            ? (top ? anchorY : imageHeight - anchorY)
            : 2 * Math.Min(centreY, imageHeight - centreY);

        var wantedFromX = horizontal ? Math.Max(0, left ? anchorX - x : x - anchorX) : 0;
        var wantedFromY = vertical ? Math.Max(0, top ? anchorY - y : y - anchorY) * ratio : 0;
        var limit = Math.Min(maxWidth, maxHeight * ratio);
        var smallest = Math.Min(limit, Math.Max(minSize, minSize * ratio));
        var width = Math.Clamp(Math.Max(wantedFromX, wantedFromY), smallest, limit);
        var height = width / ratio;

        var newX = horizontal ? (left ? anchorX - width : anchorX) : centreX - width / 2;
        var newY = vertical ? (top ? anchorY - height : anchorY) : centreY - height / 2;
        return new CropBox(newX, newY, width, height);
    }

    /// <summary>The box snapped to whole pixels, inside the image and at least 1 x 1.</summary>
    public static (int X, int Y, int Width, int Height) ToPixels(CropBox box, int imageWidth, int imageHeight)
    {
        var x = Math.Clamp((int)Math.Round(box.X), 0, imageWidth - 1);
        var y = Math.Clamp((int)Math.Round(box.Y), 0, imageHeight - 1);
        var width = Math.Clamp((int)Math.Round(box.Width), 1, imageWidth - x);
        var height = Math.Clamp((int)Math.Round(box.Height), 1, imageHeight - y);
        return (x, y, width, height);
    }

    /// <summary>A 4-bytes-per-pixel buffer turned clockwise by <paramref name="quarterTurns"/> x 90 degrees.</summary>
    public static byte[] Rotate(byte[] pixels, int width, int height, int quarterTurns)
    {
        quarterTurns &= 3;
        if (quarterTurns == 0) return pixels;

        var result = new byte[pixels.Length];
        var source = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan());
        var target = MemoryMarshal.Cast<byte, uint>(result.AsSpan());
        var targetWidth = quarterTurns == 2 ? width : height;

        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var (tx, ty) = quarterTurns switch
            {
                1 => (height - 1 - y, x),
                2 => (width - 1 - x, height - 1 - y),
                _ => (y, width - 1 - x)
            };
            target[ty * targetWidth + tx] = source[y * width + x];
        }

        return result;
    }

    /// <summary>The pixels inside the box, as a new tightly packed buffer.</summary>
    public static byte[] Cut(byte[] pixels, int imageWidth, int x, int y, int width, int height)
    {
        var result = new byte[width * height * 4];
        for (var row = 0; row < height; row++)
            Buffer.BlockCopy(pixels, ((y + row) * imageWidth + x) * 4, result, row * width * 4, width * 4);
        return result;
    }
}
