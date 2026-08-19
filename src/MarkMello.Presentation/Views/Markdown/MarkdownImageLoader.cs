using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MarkMello.Application.Abstractions;
using MarkMello.Domain;

namespace MarkMello.Presentation.Views.Markdown;

internal static class MarkdownImageLoader
{
    public static async Task<(IImage Image, Stream BackingStream)?> TryLoadAsync(
        IImageSourceResolver? resolver,
        string url,
        string? baseDirectory,
        CancellationToken cancellationToken)
    {
        if (resolver is null || string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        await using var stream = await resolver
            .TryOpenAsync(url, baseDirectory, cancellationToken)
            .ConfigureAwait(false);

        if (stream is null)
        {
            return null;
        }

        var imageBytes = await ReadAllBytesAsync(stream, cancellationToken).ConfigureAwait(false);
        if (imageBytes.Length == 0)
        {
            return null;
        }

        try
        {
            return await Dispatcher.UIThread.InvokeAsync(() => LoadImage(imageBytes));
        }
        catch
        {
            return null;
        }
    }

    public static void DisposeLoadedImage(IImage? image, Stream? backingStream)
    {
        if (image is IDisposable disposableImage)
        {
            disposableImage.Dispose();
        }

        backingStream?.Dispose();
    }

    private static async Task<byte[]> ReadAllBytesAsync(Stream stream, CancellationToken cancellationToken)
    {
        if (stream is MemoryStream memoryStream && memoryStream.TryGetBuffer(out var buffer))
        {
            if (buffer.Array is null)
            {
                return memoryStream.ToArray();
            }

            var length = checked((int)memoryStream.Length);
            return new ReadOnlySpan<byte>(buffer.Array, buffer.Offset, length).ToArray();
        }

        await using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
        return copy.ToArray();
    }

    private static (IImage Image, Stream BackingStream) LoadImage(byte[] imageBytes)
    {
        var stream = new MemoryStream(imageBytes, writable: false);
        try
        {
            if (ImageMediaType.IsSvg(imageBytes))
            {
                if (AotSafeSvgImage.TryLoad(imageBytes, out var svgImage))
                {
                    return (svgImage, stream);
                }

                throw new InvalidDataException("Unsupported SVG image.");
            }

            return (new Bitmap(stream), stream);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }
}
