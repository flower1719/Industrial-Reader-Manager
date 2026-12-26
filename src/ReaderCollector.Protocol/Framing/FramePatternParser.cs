using System.Text;

namespace ReaderCollector.Protocol.Framing;

public static class FramePatternParser
{
    public static Encoding ResolveEncoding(string? encodingName)
    {
        if (string.IsNullOrWhiteSpace(encodingName))
        {
            return Encoding.ASCII;
        }

        var normalized = encodingName.Trim();
        if (normalized.Equals("utf8", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("utf-8", StringComparison.OrdinalIgnoreCase))
        {
            return Encoding.UTF8;
        }

        return Encoding.ASCII;
    }

    public static byte[] ParseBytes(string? pattern, Encoding encoding)
    {
        ArgumentNullException.ThrowIfNull(encoding);

        if (string.IsNullOrEmpty(pattern))
        {
            return [];
        }

        if (pattern.StartsWith("HEX:", StringComparison.OrdinalIgnoreCase))
        {
            return ParseHexBytes(pattern.AsSpan(4), pattern);
        }

        return ParseEscapedLiteral(pattern.AsSpan(), pattern, encoding);
    }

    public static string[] ParseNoReadTokens(string? rawTokens)
    {
        if (string.IsNullOrWhiteSpace(rawTokens))
        {
            return [];
        }

        return rawTokens.Split(
            ',',
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    private static byte[] ParseHexBytes(ReadOnlySpan<char> hexSpan, string pattern)
    {
        var bytes = new List<byte>();
        int index = 0;

        while (index < hexSpan.Length)
        {
            while (index < hexSpan.Length && IsHexSeparator(hexSpan[index]))
            {
                index++;
            }

            if (index >= hexSpan.Length)
            {
                break;
            }

            int tokenStart = index;
            while (index < hexSpan.Length && !IsHexSeparator(hexSpan[index]))
            {
                index++;
            }

            var token = hexSpan.Slice(tokenStart, index - tokenStart);
            if (token.Length >= 2 &&
                token[0] == '0' &&
                (token[1] == 'x' || token[1] == 'X'))
            {
                token = token.Slice(2);
            }

            if (token.IsEmpty)
            {
                throw new ArgumentException(
                    $"Invalid HEX pattern '{pattern}': empty hexadecimal token.",
                    nameof(pattern));
            }

            if ((token.Length & 1) != 0)
            {
                throw new ArgumentException(
                    $"Invalid HEX pattern '{pattern}': token '{token.ToString()}' has an odd number of hexadecimal digits.",
                    nameof(pattern));
            }

            for (int i = 0; i < token.Length; i += 2)
            {
                int high = ParseHexNibble(token[i]);
                int low = ParseHexNibble(token[i + 1]);
                if (high < 0 || low < 0)
                {
                    throw new ArgumentException(
                        $"Invalid HEX pattern '{pattern}': invalid hexadecimal digits '{token.Slice(i, 2).ToString()}'.",
                        nameof(pattern));
                }

                bytes.Add((byte)((high << 4) | low));
            }
        }

        if (bytes.Count == 0)
        {
            throw new ArgumentException(
                $"Invalid HEX pattern '{pattern}': no hexadecimal bytes specified.",
                nameof(pattern));
        }

        return [.. bytes];
    }

    private static byte[] ParseEscapedLiteral(ReadOnlySpan<char> span, string pattern, Encoding encoding)
    {
        var bytes = new List<byte>(span.Length);
        int literalStart = 0;
        int i = 0;

        while (i < span.Length)
        {
            if (span[i] == '\\' && i + 1 < span.Length)
            {
                char next = span[i + 1];
                byte? escapedByte = next switch
                {
                    'r' => (byte)'\r',
                    'n' => (byte)'\n',
                    't' => (byte)'\t',
                    '0' => (byte)'\0',
                    '\\' => (byte)'\\',
                    _ => null
                };

                if (escapedByte.HasValue)
                {
                    AppendEncodedSpan(bytes, span.Slice(literalStart, i - literalStart), encoding);
                    bytes.Add(escapedByte.Value);
                    i += 2;
                    literalStart = i;
                    continue;
                }

                if (next is 'x' or 'X')
                {
                    if (i + 3 >= span.Length)
                    {
                        throw new ArgumentException(
                            $"Invalid escape sequence in pattern '{pattern}': '\\x' must be followed by two hexadecimal digits.",
                            nameof(pattern));
                    }

                    int high = ParseHexNibble(span[i + 2]);
                    int low = ParseHexNibble(span[i + 3]);
                    if (high < 0 || low < 0)
                    {
                        throw new ArgumentException(
                            $"Invalid hexadecimal escape sequence '{span.Slice(i, 4).ToString()}' in pattern '{pattern}'.",
                            nameof(pattern));
                    }

                    AppendEncodedSpan(bytes, span.Slice(literalStart, i - literalStart), encoding);
                    bytes.Add((byte)((high << 4) | low));
                    i += 4;
                    literalStart = i;
                    continue;
                }
            }

            i++;
        }

        if (literalStart < span.Length)
        {
            AppendEncodedSpan(bytes, span.Slice(literalStart), encoding);
        }

        return [.. bytes];
    }

    private static void AppendEncodedSpan(List<byte> target, ReadOnlySpan<char> slice, Encoding encoding)
    {
        if (slice.IsEmpty)
        {
            return;
        }

        int byteCount = encoding.GetByteCount(slice);
        if (byteCount <= 256)
        {
            Span<byte> stackBuf = stackalloc byte[byteCount];
            int written = encoding.GetBytes(slice, stackBuf);
            for (int i = 0; i < written; i++)
            {
                target.Add(stackBuf[i]);
            }
        }
        else
        {
            byte[] heapBuf = new byte[byteCount];
            int written = encoding.GetBytes(slice, heapBuf);
            for (int i = 0; i < written; i++)
            {
                target.Add(heapBuf[i]);
            }
        }
    }

    private static bool IsHexSeparator(char c) =>
        c is ' ' or '\t' or '\r' or '\n' or ',' or '-';

    private static int ParseHexNibble(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1
    };
}
