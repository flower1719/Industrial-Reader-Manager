namespace ReaderCollector.Application.Models;

public sealed record AuthStatusResult(
    bool Initialized,
    bool Authenticated,
    DateTimeOffset? ExpiresAt);

public enum AuthLoginOutcome
{
    Success = 0,
    InvalidKey = 1,
    Locked = 2,
    NotInitialized = 3,
    AlreadyInitialized = 4,
    InvalidFormat = 5
}

public sealed record AuthLoginResult(
    AuthLoginOutcome Outcome,
    string? SessionToken,
    DateTimeOffset? ExpiresAt,
    int RetryAfterSeconds,
    string? ErrorMessage);

public enum AuthChangeKeyOutcome
{
    Success = 0,
    InvalidCurrentKey = 1,
    InvalidNewKey = 2,
    NotInitialized = 3
}

public sealed record AuthChangeKeyResult(
    AuthChangeKeyOutcome Outcome,
    string? ErrorMessage);

public sealed record AuthSessionInfo(
    string Token,
    string ClientIp,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt);
