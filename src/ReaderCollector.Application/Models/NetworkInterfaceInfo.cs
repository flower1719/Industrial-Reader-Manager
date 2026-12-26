namespace ReaderCollector.Application.Models;

public sealed record NetworkInterfaceInfo(
    string InterfaceName,
    string Description,
    string IpAddress,
    string SubnetMask,
    bool IsLoopback);
