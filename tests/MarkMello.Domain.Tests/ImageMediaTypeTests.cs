using MarkMello.Domain;

namespace MarkMello.Domain.Tests;

public sealed class ImageMediaTypeTests
{
    // Minimal but real headers. Each is the byte prefix a decoder keys on, so a
    // sniffer that recognises these recognises the real files too.
    private static byte[] PngBytes => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];
    private static byte[] JpegBytes => [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];
    private static byte[] GifBytes => "GIF89a  "u8.ToArray();
    private static byte[] BmpBytes => [0x42, 0x4D, 0x36, 0x00, 0x00, 0x00, 0x00, 0x00];

    private static byte[] WebpBytes =>
    [
        0x52, 0x49, 0x46, 0x46, // "RIFF"
        0x24, 0x00, 0x00, 0x00, // chunk size
        0x57, 0x45, 0x42, 0x50, // "WEBP"
        0x56, 0x50, 0x38, 0x20, // "VP8 "
    ];

    [Fact]
    public void PngBytesSniffAsPng() => Assert.Equal("image/png", ImageMediaType.FromBytes(PngBytes));

    [Fact]
    public void JpegBytesSniffAsJpeg() => Assert.Equal("image/jpeg", ImageMediaType.FromBytes(JpegBytes));

    [Fact]
    public void GifBytesSniffAsGif() => Assert.Equal("image/gif", ImageMediaType.FromBytes(GifBytes));

    [Fact]
    public void WebpBytesSniffAsWebp() => Assert.Equal("image/webp", ImageMediaType.FromBytes(WebpBytes));

    [Fact]
    public void BmpBytesSniffAsBmp() => Assert.Equal("image/bmp", ImageMediaType.FromBytes(BmpBytes));

    [Fact]
    public void BareSvgRootSniffsAsSvg()
    {
        var bytes = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"10\"></svg>"u8.ToArray();

        Assert.Equal("image/svg+xml", ImageMediaType.FromBytes(bytes));
    }

    [Fact]
    public void SvgBehindXmlDeclarationSniffsAsSvg()
    {
        // This is the exact shape the four broken Jenkins badges arrive in: the
        // root element sits at offset 39, behind an XML declaration. A sniffer
        // that only inspected offset zero would miss it, and the badge would go
        // on being labelled image/png.
        // Byte-for-byte the prefix the live Jenkins badges return, newline included.
        var bytes = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<svg xmlns=\"http://www.w3.org/2000/svg\"></svg>"u8.ToArray();

        Assert.Equal(39, bytes.AsSpan().IndexOf("<svg"u8));
        Assert.Equal("image/svg+xml", ImageMediaType.FromBytes(bytes));
    }

    [Fact]
    public void SvgBehindBomAndCommentSniffsAsSvg()
    {
        byte[] bom = [0xEF, 0xBB, 0xBF];
        var body = "<!-- Generator: a tool with a long banner --><svg xmlns=\"http://www.w3.org/2000/svg\"></svg>"u8.ToArray();

        Assert.Equal("image/svg+xml", ImageMediaType.FromBytes([.. bom, .. body]));
    }

    [Fact]
    public void UppercaseSvgRootSniffsAsSvg()
        => Assert.Equal("image/svg+xml", ImageMediaType.FromBytes("<SVG xmlns=\"http://www.w3.org/2000/svg\"></SVG>"u8.ToArray()));

    [Fact]
    public void SvgRootBeyondTheScanWindowIsNotClaimed()
    {
        // The window is bounded on purpose: an unbounded scan would mean reading
        // megabytes of pixel data looking for three letters. This asserts where
        // the boundary actually sits rather than leaving it undocumented.
        var bytes = System.Text.Encoding.UTF8.GetBytes(new string(' ', 2048) + "<svg></svg>");

        Assert.Null(ImageMediaType.FromBytes(bytes));
    }

    [Fact]
    public void UnrecognisedBytesReturnNullRatherThanAGuess()
    {
        // The whole defect was a silent default standing in for "I do not know".
        // The owner has to say "I do not know" out loud so callers can decide.
        Assert.Null(ImageMediaType.FromBytes("not an image at all"u8.ToArray()));
        Assert.Null(ImageMediaType.FromBytes([]));
    }

    [Fact]
    public void RiffContainerThatIsNotWebpIsNotClaimedAsWebp()
    {
        // "RIFF" alone is a WAV/AVI container too; the payload tag at offset 8 is
        // what makes it a WebP.
        byte[] wav = [0x52, 0x49, 0x46, 0x46, 0x24, 0x00, 0x00, 0x00, 0x57, 0x41, 0x56, 0x45];

        Assert.Null(ImageMediaType.FromBytes(wav));
    }

    [Fact]
    public void TruncatedRiffHeaderIsNotClaimedAsWebp()
        => Assert.Null(ImageMediaType.FromBytes("RIFF"u8.ToArray()));

    [Theory]
    // Payloads that open with the FIRST byte of a signature but are not that
    // format. Without these, a signature could be shortened to a single byte and
    // every other test would still pass -- each format's fixture carries its full
    // magic, so a truncated check still matches it. These are what make the
    // signature lengths load-bearing.
    [InlineData(new byte[] { 0x89, 0x4C, 0x55, 0x41, 0x00, 0x00, 0x00, 0x00 })] // 0x89 then not "PNG"
    [InlineData(new byte[] { 0xFF, 0x00, 0x00, 0x00 })]                          // 0xFF then not JPEG SOI
    [InlineData(new byte[] { 0xFF, 0xD8, 0x00, 0x00 })]                          // two of JPEG's three bytes
    [InlineData(new byte[] { 0x47, 0x49, 0x46, 0x37 })]                          // "GIF7", not "GIF8"
    [InlineData(new byte[] { 0x47, 0x49, 0x00, 0x38 })]                          // "GI" then not "F8"
    public void NearMissSignaturesAreNotClaimed(byte[] bytes)
        => Assert.Null(ImageMediaType.FromBytes(bytes));

    [Fact]
    public void IsSvgAgreesWithFromBytes()
    {
        Assert.True(ImageMediaType.IsSvg("<svg></svg>"u8.ToArray()));
        Assert.False(ImageMediaType.IsSvg(PngBytes));
        Assert.False(ImageMediaType.IsSvg([]));
    }
}
