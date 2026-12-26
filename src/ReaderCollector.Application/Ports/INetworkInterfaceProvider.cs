using ReaderCollector.Application.Models;

namespace ReaderCollector.Application.Ports;

public interface INetworkInterfaceProvider
{
    IReadOnlyList<NetworkInterfaceInfo> GetAvailableIpv4Interfaces();
}
