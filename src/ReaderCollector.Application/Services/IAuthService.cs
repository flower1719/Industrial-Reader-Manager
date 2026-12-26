using ReaderCollector.Application.Models;

namespace ReaderCollector.Application.Services;

public interface IAuthService
{
    Task EnsureInitializedFromConfigAsync(CancellationToken ct = default);
    Task<AuthStatusResult> GetStatusAsync(string? sessionToken, CancellationToken ct = default);
    Task<AuthLoginResult> InitializeKeyAsync(string accessKey, string clientIp, CancellationToken ct = default);
    Task<AuthLoginResult> LoginAsync(string accessKey, string clientIp, CancellationToken ct = default);
    Task LogoutAsync(string? sessionToken, string clientIp, CancellationToken ct = default);
    Task<AuthChangeKeyResult> ChangeKeyAsync(string currentKey, string newKey, string clientIp, CancellationToken ct = default);
    bool ValidateSession(string? sessionToken, out AuthSessionInfo? session);
    int PurgeExpiredSessions();
}
