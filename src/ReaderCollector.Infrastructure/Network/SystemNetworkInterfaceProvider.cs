using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Ports;

namespace ReaderCollector.Infrastructure.Network;

public sealed class SystemNetworkInterfaceProvider : INetworkInterfaceProvider
{
    private readonly ILogger<SystemNetworkInterfaceProvider> _logger;

    public SystemNetworkInterfaceProvider(ILogger<SystemNetworkInterfaceProvider> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public IReadOnlyList<NetworkInterfaceInfo> GetAvailableIpv4Interfaces()
    {
        var results = new List<NetworkInterfaceInfo>();

        NetworkInterface[] interfaces;
        try
        {
            interfaces = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (Exception ex)
        {
            InfrastructureLogMessages.NetworkInterfaceEnumerationFailed(_logger, ex);
            return results;
        }

        for (var i = 0; i < interfaces.Length; i++)
        {
            var nic = interfaces[i];
            try
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                var ipProperties = nic.GetIPProperties();
                var unicastAddresses = ipProperties.UnicastAddresses;
                for (var j = 0; j < unicastAddresses.Count; j++)
                {
                    var unicast = unicastAddresses[j];
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    var isLoopback = nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                                     IPAddress.IsLoopback(unicast.Address);
                    var subnetMask = unicast.IPv4Mask?.ToString() ?? string.Empty;

                    results.Add(new NetworkInterfaceInfo(
                        nic.Name,
                        nic.Description,
                        unicast.Address.ToString(),
                        subnetMask,
                        isLoopback));
                }
            }
            catch (Exception ex)
            {
                InfrastructureLogMessages.NetworkInterfaceEnumerationFailed(_logger, ex);
            }
        }

        results.Sort(static (a, b) =>
        {
            var loopbackCmp = a.IsLoopback.CompareTo(b.IsLoopback);
            if (loopbackCmp != 0)
            {
                return loopbackCmp;
            }

            var nameCmp = string.Compare(a.InterfaceName, b.InterfaceName, StringComparison.OrdinalIgnoreCase);
            return nameCmp != 0
                ? nameCmp
                : string.Compare(a.IpAddress, b.IpAddress, StringComparison.Ordinal);
        });

        return results;
    }
}
