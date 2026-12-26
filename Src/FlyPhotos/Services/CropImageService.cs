#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using NLog;

namespace FlyPhotos.Services;

/// <summary>A downsized copy of the file for the crop screen. Width/Height are upright (EXIF applied).</summary>
internal sealed record CropSource(string Path, int Width, int Height, byte[] Preview, int PreviewWidth,
    int PreviewHeight, bool CanReplace);

/// <summary>Reads and writes the files being cropped, using the Windows imaging codecs.</summary>
internal static class CropImageService
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private const int PreviewMaxSide = 2048;

    private static readonly HashSet<string> SameFormat = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff" };

    // Readable (given the Windows codec) but saved as a copy in another format.
    private static readonly HashSet<string> CopyOnly = new(StringComparer.OrdinalIgnoreCase)
        { ".heic", ".heif", ".avif", ".webp" };

    // Photo details carried over to the cropped file. Orientation is left out: the pixels are saved upright.
    private static readonly string[] MetadataKeys =
    [
        "System.Photo.DateTaken", "System.Photo.CameraManufacturer", "System.Photo.CameraModel",
        "System.Photo.ExposureTime", "System.Photo.FNumber", "System.Photo.ISOSpeed", "System.Photo.FocalLength"
    ];

    public static bool IsSupported(string path)
    {
        var extension = Path.GetExtension(path);
        return SameFormat.Contains(extension) || CopyOnly.Contains(extension);
    }

    public static async Task<CropSource> LoadAsync(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var stream = file.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream);

        var width = (int)decoder.OrientedPixelWidth;
        var height = (int)decoder.OrientedPixelHeight;
        var scale = Math.Min(1.0, (double)PreviewMaxSide / Math.Max(width, height));
        var previewWidth = Math.Max(1, (int)Math.Round(width * scale));
        var previewHeight = Math.Max(1, (int)Math.Round(height * scale));

        // The scale is applied before the EXIF rotation, so it is given in the file's own orientation.
        var sideways = decoder.OrientedPixelWidth != decoder.PixelWidth;
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)(sideways ? previewHeight : previewWidth),
            ScaledHeight = (uint)(sideways ? previewWidth : previewHeight),
            InterpolationMode = BitmapInterpolationMode.Fant
        };
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);

        var canReplace = SameFormat.Contains(Path.GetExtension(path)) && decoder.FrameCount == 1;
        return new CropSource(path, width, height, data.DetachPixelData(), previewWidth, previewHeight, canReplace);
    }

    /// <summary>
    /// Saves the box (in pixels of the image after turning it) and returns the path written. The result is written
    /// to a temporary file first, so a failure never leaves the original half-written.
    /// </summary>
    public static async Task<string> SaveAsync(CropSource source, int quarterTurns,
        (int X, int Y, int Width, int Height) box, bool replaceOriginal)
    {
        var extension = Path.GetExtension(source.Path);
        if (!SameFormat.Contains(extension))
            extension = extension.Equals(".webp", StringComparison.OrdinalIgnoreCase) ? ".png" : ".jpg";
        var folder = Path.GetDirectoryName(source.Path)!;
        var temp = Path.Combine(folder, $"{Guid.NewGuid():N}.croptmp");

        try
        {
            await WriteAsync(source.Path, temp, extension, quarterTurns, box);

            if (replaceOriginal)
            {
                File.Replace(temp, source.Path, null); // keeps the creation date and permissions
                return source.Path;
            }

            var name = Path.GetFileNameWithoutExtension(source.Path);
            var target = Path.Combine(folder, $"{name} (cropped){extension}");
            for (var i = 2; File.Exists(target); i++)
                target = Path.Combine(folder, $"{name} (cropped {i}){extension}");
            File.Move(temp, target);
            return target;
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception ex) { Logger.Warn(ex, "Could not delete {0}", temp); }
        }
    }

    private static async Task WriteAsync(string sourcePath, string targetPath, string extension, int quarterTurns,
        (int X, int Y, int Width, int Height) box)
    {
        using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var inputStream = input.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(inputStream);

        var isJpeg = extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                     || extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);
        var alpha = isJpeg ? BitmapAlphaMode.Ignore : BitmapAlphaMode.Straight;

        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, alpha, new BitmapTransform(),
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        var width = (int)decoder.OrientedPixelWidth;
        var height = (int)decoder.OrientedPixelHeight;
        var full = data.DetachPixelData();

        var pixels = await Task.Run(() =>
        {
            var turned = CropGeometry.Rotate(full, width, height, quarterTurns);
            var turnedWidth = (quarterTurns & 1) == 0 ? width : height;
            return CropGeometry.Cut(turned, turnedWidth, box.X, box.Y, box.Width, box.Height);
        });

        using var output = new FileStream(targetPath, FileMode.CreateNew, FileAccess.ReadWrite);
        using var outputStream = output.AsRandomAccessStream();

        var encoderId = extension.ToLowerInvariant() switch
        {
            ".png" => BitmapEncoder.PngEncoderId,
            ".bmp" => BitmapEncoder.BmpEncoderId,
            ".tif" or ".tiff" => BitmapEncoder.TiffEncoderId,
            _ => BitmapEncoder.JpegEncoderId
        };
        var options = new BitmapPropertySet();
        if (isJpeg) options.Add("ImageQuality", new BitmapTypedValue(0.95f, PropertyType.Single));
        var encoder = await BitmapEncoder.CreateAsync(encoderId, outputStream, options);

        encoder.SetPixelData(BitmapPixelFormat.Bgra8, alpha, (uint)box.Width, (uint)box.Height,
            decoder.DpiX, decoder.DpiY, pixels);

        try
        {
            var metadata = await decoder.BitmapProperties.GetPropertiesAsync(MetadataKeys);
            if (metadata.Count > 0) await encoder.BitmapProperties.SetPropertiesAsync(metadata);
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Photo details could not be copied to the cropped file.");
        }

        await encoder.FlushAsync();
    }
}
