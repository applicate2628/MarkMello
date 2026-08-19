namespace MarkMello.Domain;

/// <summary>
/// Single owner of the "what kind of image is this?" rule.
///
/// A media type is a property of the BYTES, never of the name. A file name is a
/// hint that any URL is free to omit or to get wrong, and badge endpoints
/// (Jenkins, Shields, Grafana) omit it by design because the path addresses an
/// endpoint, not a file: "…/job/dealii/badge/icon" has no extension to read.
///
/// Every transport the image resolver supports — HTTP, local file, data: URI —
/// hands the caller the same thing: bytes. Only one of them (HTTP) also carries
/// a declared content type, and even that one is a claim by the server rather
/// than a fact about the payload. So the bytes are the single source of truth,
/// and this type is the single owner of that rule for every rendering path.
/// </summary>
public static class ImageMediaType
{
    public const string Png = "image/png";
    public const string Jpeg = "image/jpeg";
    public const string Gif = "image/gif";
    public const string Webp = "image/webp";
    public const string Bmp = "image/bmp";
    public const string Svg = "image/svg+xml";

    /// <summary>
    /// How far into the payload the SVG root element is looked for. SVG is
    /// text, so unlike every other format here it has no magic number at a
    /// fixed offset: a real file may open with a byte-order mark, an XML
    /// declaration, a licence comment or a DOCTYPE before the root tag. The
    /// Jenkins badges that motivated this rule carry their root tag at offset
    /// 39, behind an XML declaration.
    /// </summary>
    private const int SvgScanWindow = 1024;

    private static ReadOnlySpan<byte> PngMagic => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static ReadOnlySpan<byte> JpegMagic => [0xFF, 0xD8, 0xFF];
    private static ReadOnlySpan<byte> GifMagic => "GIF8"u8;
    private static ReadOnlySpan<byte> BmpMagic => "BM"u8;
    private static ReadOnlySpan<byte> RiffMagic => "RIFF"u8;
    private static ReadOnlySpan<byte> WebpMagic => "WEBP"u8;
    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    /// <summary>
    /// Classifies the payload, or returns null when the bytes match no format
    /// this type recognises. Null means "these bytes did not say" — it is a
    /// signal for the caller to fall back, never a licence to guess a default.
    /// </summary>
    public static string? FromBytes(ReadOnlySpan<byte> bytes)
    {
        // Fixed-offset magic numbers first: they are exact, so nothing else can
        // be mistaken for them. The two weakest tests run last -- the SVG scan
        // because it searches a window rather than an offset, and BMP because
        // its signature is only two bytes wide.
        if (bytes.StartsWith(PngMagic))
        {
            return Png;
        }

        if (bytes.StartsWith(JpegMagic))
        {
            return Jpeg;
        }

        if (bytes.StartsWith(GifMagic))
        {
            return Gif;
        }

        // RIFF is a container; the four bytes at offset 8 name the payload.
        if (bytes.StartsWith(RiffMagic) && bytes.Length >= 12 && bytes[8..12].SequenceEqual(WebpMagic))
        {
            return Webp;
        }

        if (IsSvg(bytes))
        {
            return Svg;
        }

        if (bytes.StartsWith(BmpMagic))
        {
            return Bmp;
        }

        return null;
    }

    /// <summary>
    /// True when the payload opens an SVG document within <see cref="SvgScanWindow"/>
    /// bytes, looking past a byte-order mark, an XML declaration or a comment.
    /// </summary>
    public static bool IsSvg(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Utf8Bom))
        {
            bytes = bytes[Utf8Bom.Length..];
        }

        var window = bytes.Length > SvgScanWindow ? bytes[..SvgScanWindow] : bytes;

        // Deliberately an ASCII byte comparison rather than a decode-and-search:
        // it allocates nothing and cannot pick up a locale-dependent casing rule.
        for (var i = 0; i + 3 < window.Length; i++)
        {
            if (window[i] == (byte)'<'
                && (window[i + 1] is (byte)'s' or (byte)'S')
                && (window[i + 2] is (byte)'v' or (byte)'V')
                && (window[i + 3] is (byte)'g' or (byte)'G'))
            {
                return true;
            }
        }

        return false;
    }
}
