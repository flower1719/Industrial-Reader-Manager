using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace ReaderCollector.Host.Security;

public sealed class CidrNetwork
{
    private readonly AddressFamily _addressFamily;
    private readonly byte[] _networkBytes;
    private readonly int _prefixLength;

    private CidrNetwork(AddressFamily addressFamily, byte[] networkBytes, int prefixLength)
    {
        _addressFamily = addressFamily;
        _networkBytes = networkBytes;
        _prefixLength = prefixLength;
    }

    public AddressFamily AddressFamily => _addressFamily;
    public int PrefixLength => _prefixLength;

    public static bool TryParse(string? input, out CidrNetwork? network)
    {
        network = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var trimmed = input.Trim();
        var slashIndex = trimmed.IndexOf('/');
        string ipPart;
        int? parsedPrefix = null;

        if (slashIndex >= 0)
        {
            if (trimmed.IndexOf('/', slashIndex + 1) >= 0)
            {
                return false;
            }

            ipPart = trimmed[..slashIndex].Trim();
            var prefixPart = trimmed[(slashIndex + 1)..].Trim();
            if (!int.TryParse(prefixPart, NumberStyles.None, CultureInfo.InvariantCulture, out var prefix))
            {
                return false;
            }

            parsedPrefix = prefix;
        }
        else
        {
            ipPart = trimmed;
        }

        if (!IPAddress.TryParse(ipPart, out var address))
        {
            return false;
        }

        if (address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
        {
            return false;
        }

        int prefixLength;
        if (address.IsIPv4MappedToIPv6)
        {
            if (!parsedPrefix.HasValue)
            {
                address = address.MapToIPv4();
                prefixLength = 32;
            }
            else if (parsedPrefix.Value is >= 96 and <= 128)
            {
                address = address.MapToIPv4();
                prefixLength = parsedPrefix.Value - 96;
            }
            else
            {
                prefixLength = parsedPrefix.Value;
            }
        }
        else
        {
            var maxBits = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
            prefixLength = parsedPrefix ?? maxBits;
        }

        var maxAllowedBits = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (prefixLength < 0 || prefixLength > maxAllowedBits)
        {
            return false;
        }

        var bytes = address.GetAddressBytes();
        ApplyPrefixMask(bytes, prefixLength);

        network = new CidrNetwork(address.AddressFamily, bytes, prefixLength);
        return true;
    }

    public bool Contains(IPAddress? address)
    {
        if (address is null)
        {
            return false;
        }

        var normalized = NormalizeAddress(address);
        if (normalized.AddressFamily != _addressFamily)
        {
            return false;
        }

        if (_prefixLength == 0)
        {
            return true;
        }

        Span<byte> candidateBytes = stackalloc byte[16];
        if (!normalized.TryWriteBytes(candidateBytes, out var written) || written != _networkBytes.Length)
        {
            return false;
        }

        var fullBytes = _prefixLength / 8;
        for (var i = 0; i < fullBytes; i++)
        {
            if (candidateBytes[i] != _networkBytes[i])
            {
                return false;
            }
        }

        var remainingBits = _prefixLength % 8;
        if (remainingBits > 0)
        {
            var mask = (byte)(0xFF << (8 - remainingBits));
            if ((candidateBytes[fullBytes] & mask) != _networkBytes[fullBytes])
            {
                return false;
            }
        }

        return true;
    }

    public static IPAddress NormalizeAddress(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static void ApplyPrefixMask(byte[] bytes, int prefixLength)
    {
        var fullBytes = prefixLength / 8;
        var remainingBits = prefixLength % 8;

        if (fullBytes < bytes.Length)
        {
            if (remainingBits > 0)
            {
                var mask = (byte)(0xFF << (8 - remainingBits));
                bytes[fullBytes] = (byte)(bytes[fullBytes] & mask);
                fullBytes++;
            }

            for (var i = fullBytes; i < bytes.Length; i++)
            {
                bytes[i] = 0;
            }
        }
    }
}
