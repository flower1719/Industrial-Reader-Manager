using System.Text;
using ReaderCollector.Protocol.Framing;
using Xunit;

namespace ReaderCollector.Protocol.Tests;

public sealed class FramePatternParserTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void ParseBytes_NullOrEmptyPattern_ReturnsEmptyArray(string? pattern)
    {
        byte[] result = FramePatternParser.ParseBytes(pattern, Encoding.ASCII);

        Assert.Empty(result);
    }

    [Fact]
    public void ParseBytes_NullEncoding_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => FramePatternParser.ParseBytes("\\r\\n", null!));
    }

    [Theory]
    [InlineData("\\r\\n", new byte[] { 0x0D, 0x0A })]
    [InlineData("\\n", new byte[] { 0x0A })]
    [InlineData("\\r", new byte[] { 0x0D })]
    [InlineData("\\t", new byte[] { 0x09 })]
    [InlineData("\\0", new byte[] { 0x00 })]
    [InlineData("\\\\", new byte[] { 0x5C })]
    [InlineData("\\x02\\x03", new byte[] { 0x02, 0x03 })]
    [InlineData("\\X02\\xFF", new byte[] { 0x02, 0xFF })]
    [InlineData("STX\\r\\n", new byte[] { (byte)'S', (byte)'T', (byte)'X', 0x0D, 0x0A })]
    [InlineData("\\x02OK\\t\\0\\\\\\r\\n", new byte[] { 0x02, (byte)'O', (byte)'K', 0x09, 0x00, 0x5C, 0x0D, 0x0A })]
    public void ParseBytes_StandardEscapes_ReturnsExpectedBytes(string pattern, byte[] expected)
    {
        byte[] result = FramePatternParser.ParseBytes(pattern, Encoding.ASCII);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void ParseBytes_Utf8LiteralWithEscapes_UsesProvidedEncoding()
    {
        byte[] result = FramePatternParser.ParseBytes("条码\\r\\n", Encoding.UTF8);

        byte[] expected = [.. Encoding.UTF8.GetBytes("条码"), 0x0D, 0x0A];
        Assert.Equal(expected, result);
    }

    [Fact]
    public void ParseBytes_LongLiteralOver256Bytes_EncodesCompletely()
    {
        string longLiteral = new('A', 300);

        byte[] result = FramePatternParser.ParseBytes(longLiteral + "\\r\\n", Encoding.ASCII);

        Assert.Equal(302, result.Length);
        Assert.Equal((byte)'A', result[0]);
        Assert.Equal((byte)'A', result[299]);
        Assert.Equal(0x0D, result[300]);
        Assert.Equal(0x0A, result[301]);
    }

    [Theory]
    [InlineData("HEX:0D0A", new byte[] { 0x0D, 0x0A })]
    [InlineData("hex:0d 0a", new byte[] { 0x0D, 0x0A })]
    [InlineData("Hex:02-03", new byte[] { 0x02, 0x03 })]
    [InlineData("HEX:0x02,0x03", new byte[] { 0x02, 0x03 })]
    [InlineData("hex:0X02, 0x0D - 0X0A\tFF", new byte[] { 0x02, 0x0D, 0x0A, 0xFF })]
    [InlineData("HEX: 00 7F 80 FF ", new byte[] { 0x00, 0x7F, 0x80, 0xFF })]
    public void ParseBytes_HexFormat_ParsesCaseInsensitivelyWithSeparatorsAndPrefixes(
        string pattern,
        byte[] expected)
    {
        byte[] result = FramePatternParser.ParseBytes(pattern, Encoding.ASCII);

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("HEX:")]
    [InlineData("HEX:   ")]
    [InlineData("HEX: , - ")]
    [InlineData("HEX:0x")]
    [InlineData("HEX:0X,0x02")]
    [InlineData("HEX:A")]
    [InlineData("HEX:0D0")]
    [InlineData("HEX:ZZ")]
    [InlineData("HEX:0G")]
    [InlineData("HEX:02,1Z")]
    [InlineData("\\x")]
    [InlineData("\\x2")]
    [InlineData("\\xZZ")]
    [InlineData("ABC\\x1G")]
    public void ParseBytes_InvalidHexPatternOrEscape_ThrowsArgumentException(string invalidPattern)
    {
        Assert.Throws<ArgumentException>(() => FramePatternParser.ParseBytes(invalidPattern, Encoding.ASCII));
    }

    [Theory]
    [InlineData("ASCII", "us-ascii")]
    [InlineData("ascii", "us-ascii")]
    [InlineData("  ASCII  ", "us-ascii")]
    [InlineData("UTF-8", "utf-8")]
    [InlineData("utf-8", "utf-8")]
    [InlineData("utf8", "utf-8")]
    [InlineData("UTF8", "utf-8")]
    [InlineData("  utf8  ", "utf-8")]
    [InlineData(null, "us-ascii")]
    [InlineData("", "us-ascii")]
    [InlineData("   ", "us-ascii")]
    [InlineData("GB2312", "us-ascii")]
    [InlineData("unknown-encoding", "us-ascii")]
    public void ResolveEncoding_ResolvesExpectedEncodingOrFallsBackToAscii(
        string? encodingName,
        string expectedWebName)
    {
        Encoding encoding = FramePatternParser.ResolveEncoding(encodingName);

        Assert.Equal(expectedWebName, encoding.WebName);
    }

    [Fact]
    public void ParseNoReadTokens_SingleToken_ReturnsSingleTrimmedEntry()
    {
        string[] tokens = FramePatternParser.ParseNoReadTokens("  NoRead  ");

        string token = Assert.Single(tokens);
        Assert.Equal("NoRead", token);
    }

    [Fact]
    public void ParseNoReadTokens_MultipleCommaSeparatedWithWhitespace_TrimsAndRemovesEmpty()
    {
        string[] tokens = FramePatternParser.ParseNoReadTokens(" NoRead , NG , ,  ERROR ,  ");

        Assert.Equal(["NoRead", "NG", "ERROR"], tokens);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(",,,")]
    [InlineData(" ,  , ")]
    public void ParseNoReadTokens_NullOrEmptyOrSeparatorsOnly_ReturnsEmptyArray(string? rawTokens)
    {
        string[] tokens = FramePatternParser.ParseNoReadTokens(rawTokens);

        Assert.Empty(tokens);
    }
}
