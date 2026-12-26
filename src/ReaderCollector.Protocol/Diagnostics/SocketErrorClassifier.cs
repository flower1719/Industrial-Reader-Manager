using System.Net.Sockets;

namespace ReaderCollector.Protocol.Diagnostics;

public static class SocketErrorClassifier
{
    public static (ReaderProbeStatus Status, string DiagnosticMessage) Classify(
        SocketError socketError,
        bool isLocalBind = false,
        bool isTimeout = false)
    {
        if (isLocalBind)
        {
            return socketError switch
            {
                SocketError.AddressNotAvailable => (
                    ReaderProbeStatus.LocalBindFailed,
                    "出口网卡绑定失败：本机不存在指定的本地 IP 地址，请检查网卡状态或清空 LocalBindAddress（SocketError: AddressNotAvailable）。"),
                SocketError.AddressAlreadyInUse => (
                    ReaderProbeStatus.LocalBindFailed,
                    "出口网卡绑定失败：本地端点已被占用，请稍后重试或检查本机网络配置（SocketError: AddressAlreadyInUse）。"),
                SocketError.AccessDenied => (
                    ReaderProbeStatus.LocalBindFailed,
                    "出口网卡绑定失败：当前进程权限不足，无法绑定指定的本地网卡地址（SocketError: AccessDenied）。"),
                SocketError.AddressFamilyNotSupported => (
                    ReaderProbeStatus.LocalBindFailed,
                    "出口网卡绑定失败：本地绑定地址与目标主机地址族（IPv4/IPv6）不匹配（SocketError: AddressFamilyNotSupported）。"),
                _ => (
                    ReaderProbeStatus.LocalBindFailed,
                    $"出口网卡绑定失败：无法绑定指定的本地网卡地址，请检查本机 IP 与路由配置（SocketError: {socketError}）。")
            };
        }

        if (isTimeout || socketError == SocketError.TimedOut)
        {
            return (
                ReaderProbeStatus.ConnectTimeout,
                "TCP 建链超时：目标设备无响应或被跨网段防火墙丢弃，请检查设备电源、网线、网关路由及防火墙策略。");
        }

        return socketError switch
        {
            SocketError.HostNotFound or
            SocketError.NoData or
            SocketError.TryAgain or
            SocketError.NoRecovery => (
                ReaderProbeStatus.DnsFailed,
                $"域名解析失败：无法解析目标主机名，请检查主机名拼写或 DNS 服务器配置（SocketError: {socketError}）。"),

            SocketError.NetworkUnreachable or
            SocketError.NetworkDown or
            SocketError.NetworkReset => (
                ReaderProbeStatus.NetworkUnreachable,
                $"目标网段不可达：本机缺少通往目标子网的路由或出口网卡未就绪，请检查默认网关、静态路由与 LocalBindAddress 配置（SocketError: {socketError}）。"),

            SocketError.HostUnreachable or
            SocketError.HostDown => (
                ReaderProbeStatus.HostUnreachable,
                $"目标主机不可达：网段路由可达但目标设备未响应，请检查目标 IP 是否正确、设备是否在线及交换机 VLAN 配置（SocketError: {socketError}）。"),

            SocketError.ConnectionRefused => (
                ReaderProbeStatus.ConnectionRefused,
                "连接被目标主机拒绝：目标设备网络可达，但指定 TCP 端口未监听，请确认读码器已开启 TCP Server 模式且端口号一致（SocketError: ConnectionRefused）。"),

            _ => (
                ReaderProbeStatus.UnknownError,
                $"TCP 连接失败（SocketError: {socketError}），请检查目标地址、端口、跨网段路由与防火墙配置。")
        };
    }

    public static (ReaderProbeStatus Status, string DiagnosticMessage) ClassifyException(
        Exception exception,
        bool isLocalBind = false,
        bool isTimeout = false)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (exception is SocketException socketEx)
        {
            return Classify(
                socketEx.SocketErrorCode,
                isLocalBind: isLocalBind,
                isTimeout: isTimeout || socketEx.SocketErrorCode == SocketError.TimedOut);
        }

        if (isLocalBind)
        {
            return (
                ReaderProbeStatus.LocalBindFailed,
                $"出口网卡绑定失败：{exception.Message}");
        }

        if (isTimeout || exception is TimeoutException)
        {
            return Classify(SocketError.TimedOut, isLocalBind: false, isTimeout: true);
        }

        return (
            ReaderProbeStatus.UnknownError,
            $"TCP 连接失败：{exception.Message}");
    }
}
