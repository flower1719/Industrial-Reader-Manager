using System.Net.Sockets;
using ReaderCollector.Protocol.Diagnostics;
using Xunit;

namespace ReaderCollector.Protocol.Tests;

public sealed class SocketErrorClassifierTests
{
    [Theory]
    [InlineData(SocketError.HostNotFound)]
    [InlineData(SocketError.NoData)]
    [InlineData(SocketError.TryAgain)]
    [InlineData(SocketError.NoRecovery)]
    public void Classify_DnsErrors_MapsToDnsFailedWithChineseGuidance(SocketError socketError)
    {
        var (status, message) = SocketErrorClassifier.Classify(socketError);

        Assert.Equal(ReaderProbeStatus.DnsFailed, status);
        Assert.False(string.IsNullOrWhiteSpace(message));
        Assert.Contains("域名解析失败", message);
        Assert.Contains(socketError.ToString(), message);
    }

    [Theory]
    [InlineData(SocketError.NetworkUnreachable)]
    [InlineData(SocketError.NetworkDown)]
    [InlineData(SocketError.NetworkReset)]
    public void Classify_NetworkErrors_MapsToNetworkUnreachableWithChineseGuidance(SocketError socketError)
    {
        var (status, message) = SocketErrorClassifier.Classify(socketError);

        Assert.Equal(ReaderProbeStatus.NetworkUnreachable, status);
        Assert.False(string.IsNullOrWhiteSpace(message));
        Assert.Contains("目标网段不可达", message);
        Assert.Contains(socketError.ToString(), message);
    }

    [Theory]
    [InlineData(SocketError.HostUnreachable)]
    [InlineData(SocketError.HostDown)]
    public void Classify_HostErrors_MapsToHostUnreachableWithChineseGuidance(SocketError socketError)
    {
        var (status, message) = SocketErrorClassifier.Classify(socketError);

        Assert.Equal(ReaderProbeStatus.HostUnreachable, status);
        Assert.False(string.IsNullOrWhiteSpace(message));
        Assert.Contains("目标主机不可达", message);
        Assert.Contains(socketError.ToString(), message);
    }

    [Theory]
    [InlineData(SocketError.TimedOut, false)]
    [InlineData(SocketError.OperationAborted, true)]
    [InlineData(SocketError.ConnectionRefused, true)]
    public void Classify_Timeout_MapsToConnectTimeoutWithChineseGuidance(SocketError socketError, bool isTimeout)
    {
        var (status, message) = SocketErrorClassifier.Classify(socketError, isLocalBind: false, isTimeout: isTimeout);

        Assert.Equal(ReaderProbeStatus.ConnectTimeout, status);
        Assert.False(string.IsNullOrWhiteSpace(message));
        Assert.Contains("TCP 建链超时", message);
    }

    [Fact]
    public void Classify_ConnectionRefused_MapsToConnectionRefusedWithChineseGuidance()
    {
        var (status, message) = SocketErrorClassifier.Classify(SocketError.ConnectionRefused);

        Assert.Equal(ReaderProbeStatus.ConnectionRefused, status);
        Assert.False(string.IsNullOrWhiteSpace(message));
        Assert.Contains("连接被目标主机拒绝", message);
        Assert.Contains("ConnectionRefused", message);
    }

    [Theory]
    [InlineData(SocketError.AddressNotAvailable, "本地 IP")]
    [InlineData(SocketError.AddressAlreadyInUse, "已被占用")]
    [InlineData(SocketError.AccessDenied, "权限不足")]
    [InlineData(SocketError.AddressFamilyNotSupported, "地址族")]
    [InlineData(SocketError.Fault, "无法绑定")]
    public void Classify_LocalBindErrors_MapsToLocalBindFailedWithSpecificChineseGuidance(
        SocketError socketError,
        string expectedKeyword)
    {
        var (status, message) = SocketErrorClassifier.Classify(socketError, isLocalBind: true);

        Assert.Equal(ReaderProbeStatus.LocalBindFailed, status);
        Assert.False(string.IsNullOrWhiteSpace(message));
        Assert.Contains("出口网卡绑定失败", message);
        Assert.Contains(expectedKeyword, message);
        Assert.Contains(socketError.ToString(), message);
    }

    [Theory]
    [InlineData(SocketError.ConnectionReset)]
    [InlineData(SocketError.ConnectionAborted)]
    [InlineData(SocketError.Fault)]
    [InlineData(SocketError.NotConnected)]
    public void Classify_UnmappedErrors_MapsToUnknownErrorWithChineseGuidance(SocketError socketError)
    {
        var (status, message) = SocketErrorClassifier.Classify(socketError);

        Assert.Equal(ReaderProbeStatus.UnknownError, status);
        Assert.False(string.IsNullOrWhiteSpace(message));
        Assert.Contains("TCP 连接失败", message);
        Assert.Contains(socketError.ToString(), message);
    }

    [Fact]
    public void ClassifyException_NullException_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => SocketErrorClassifier.ClassifyException(null!));
    }

    [Fact]
    public void ClassifyException_SocketException_DelegatesToSocketErrorMapping()
    {
        var ex = new SocketException((int)SocketError.ConnectionRefused);

        var (status, message) = SocketErrorClassifier.ClassifyException(ex);

        Assert.Equal(ReaderProbeStatus.ConnectionRefused, status);
        Assert.Contains("连接被目标主机拒绝", message);
    }

    [Fact]
    public void ClassifyException_LocalBindNonSocketException_ReturnsLocalBindFailed()
    {
        var ex = new InvalidOperationException("Bind failed");

        var (status, message) = SocketErrorClassifier.ClassifyException(ex, isLocalBind: true);

        Assert.Equal(ReaderProbeStatus.LocalBindFailed, status);
        Assert.Contains("出口网卡绑定失败", message);
        Assert.Contains("Bind failed", message);
    }

    [Fact]
    public void ClassifyException_TimeoutException_ReturnsConnectTimeout()
    {
        var ex = new TimeoutException("Timed out");

        var (status, message) = SocketErrorClassifier.ClassifyException(ex);

        Assert.Equal(ReaderProbeStatus.ConnectTimeout, status);
        Assert.Contains("TCP 建链超时", message);
    }

    [Fact]
    public void ClassifyException_GenericException_ReturnsUnknownError()
    {
        var ex = new InvalidOperationException("Unexpected failure");

        var (status, message) = SocketErrorClassifier.ClassifyException(ex);

        Assert.Equal(ReaderProbeStatus.UnknownError, status);
        Assert.Contains("TCP 连接失败", message);
        Assert.Contains("Unexpected failure", message);
    }
}
