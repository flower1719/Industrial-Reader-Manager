using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Options;
using ReaderCollector.Application.Ports;

namespace ReaderCollector.Application.Services;

public sealed class AuthService : IAuthService, IDisposable
{
    private const string KeyHashSettingKey = "auth.key_hash";
    private const string KeySaltSettingKey = "auth.key_salt";
    private const int Pbkdf2Iterations = 100_000;
    private const int SaltByteLength = 32;
    private const int HashByteLength = 32;
    private const int SessionTokenByteLength = 32;
    private const int MinAccessKeyLength = 6;
    private const int MaxConsecutiveFailures = 5;
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StaleFailureWindow = TimeSpan.FromMinutes(10);

    private readonly ISystemSettingRepository _settings;
    private readonly ILogQueryService _logQueryService;
    private readonly IOptions<CollectorOptions> _options;
    private readonly ILogger<AuthService> _logger;

    private readonly SemaphoreSlim _keyMutationGate = new(1, 1);
    private readonly Lock _evictLock = new();
    private readonly ConcurrentDictionary<string, AuthSessionInfo> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, FailedAttemptState> _failedAttempts = new(StringComparer.OrdinalIgnoreCase);

    public AuthService(
        ISystemSettingRepository settings,
        ILogQueryService logQueryService,
        IOptions<CollectorOptions> options,
        ILogger<AuthService> logger)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _logQueryService = logQueryService ?? throw new ArgumentNullException(nameof(logQueryService));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task EnsureInitializedFromConfigAsync(CancellationToken ct = default)
    {
        var configuredKey = _options.Value.InitialAccessKey;
        if (string.IsNullOrEmpty(configuredKey))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(configuredKey) || configuredKey.Length < MinAccessKeyLength)
        {
            ApplicationLogMessages.AuthConfigKeyTooShort(_logger, MinAccessKeyLength);
            return;
        }

        await _keyMutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var existingHash = await _settings.GetAsync(KeyHashSettingKey, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(existingHash))
            {
                return;
            }

            var (hashBase64, saltBase64) = HashAccessKey(configuredKey);
            await _settings.SetAsync(KeySaltSettingKey, saltBase64, ct).ConfigureAwait(false);
            await _settings.SetAsync(KeyHashSettingKey, hashBase64, ct).ConfigureAwait(false);
        }
        finally
        {
            _keyMutationGate.Release();
        }

        ApplicationLogMessages.AuthKeyInitializedFromConfig(_logger);
        await _logQueryService.RecordAuditAsync(
            "已从配置文件完成系统访问密钥初始化。",
            EventLogLevels.Info,
            "SYSTEM",
            EventLogCategories.Audit,
            ct).ConfigureAwait(false);
    }

    public async Task<AuthStatusResult> GetStatusAsync(string? sessionToken, CancellationToken ct = default)
    {
        var existingHash = await _settings.GetAsync(KeyHashSettingKey, ct).ConfigureAwait(false);
        var initialized = !string.IsNullOrWhiteSpace(existingHash);
        if (!initialized)
        {
            return new AuthStatusResult(false, false, null);
        }

        var authenticated = ValidateSession(sessionToken, out var session);
        return new AuthStatusResult(true, authenticated, authenticated ? session!.ExpiresAt : null);
    }

    public async Task<AuthLoginResult> InitializeKeyAsync(
        string accessKey,
        string clientIp,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(accessKey) || accessKey.Length < MinAccessKeyLength)
        {
            return new AuthLoginResult(
                AuthLoginOutcome.InvalidFormat,
                null,
                null,
                0,
                $"访问密钥长度不能少于 {MinAccessKeyLength} 位且不能全为空白字符。");
        }

        var ip = NormalizeClientIp(clientIp);

        await _keyMutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var existingHash = await _settings.GetAsync(KeyHashSettingKey, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(existingHash))
            {
                return new AuthLoginResult(
                    AuthLoginOutcome.AlreadyInitialized,
                    null,
                    null,
                    0,
                    "系统访问密钥已初始化，请直接进行密钥登录。");
            }

            var (hashBase64, saltBase64) = HashAccessKey(accessKey);
            await _settings.SetAsync(KeySaltSettingKey, saltBase64, ct).ConfigureAwait(false);
            await _settings.SetAsync(KeyHashSettingKey, hashBase64, ct).ConfigureAwait(false);
        }
        finally
        {
            _keyMutationGate.Release();
        }

        var session = IssueSession(ip);
        ApplicationLogMessages.AuthKeyInitializedByClient(_logger, ip);
        await _logQueryService.RecordAuditAsync(
            $"来源 IP {ip} 完成系统访问密钥首次初始化并建立会话。",
            EventLogLevels.Info,
            "SYSTEM",
            EventLogCategories.Audit,
            ct).ConfigureAwait(false);

        return new AuthLoginResult(
            AuthLoginOutcome.Success,
            session.Token,
            session.ExpiresAt,
            0,
            null);
    }

    public async Task<AuthLoginResult> LoginAsync(
        string accessKey,
        string clientIp,
        CancellationToken ct = default)
    {
        var ip = NormalizeClientIp(clientIp);

        var storedHash = await _settings.GetAsync(KeyHashSettingKey, ct).ConfigureAwait(false);
        var storedSalt = await _settings.GetAsync(KeySaltSettingKey, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(storedHash) || string.IsNullOrWhiteSpace(storedSalt))
        {
            return new AuthLoginResult(
                AuthLoginOutcome.NotInitialized,
                null,
                null,
                0,
                "系统尚未初始化访问密钥，请先设置初始访问密钥。");
        }

        var now = DateTimeOffset.UtcNow;
        if (TryGetActiveLockoutSeconds(ip, now, out var remainingSeconds))
        {
            return new AuthLoginResult(
                AuthLoginOutcome.Locked,
                null,
                null,
                remainingSeconds,
                $"该来源 IP 连续失败次数过多，已临时锁定，请 {remainingSeconds} 秒后重试。");
        }

        if (VerifyAccessKey(accessKey, storedHash, storedSalt))
        {
            _failedAttempts.TryRemove(ip, out _);
            var session = IssueSession(ip);

            ApplicationLogMessages.AuthLoginSucceeded(_logger, ip);
            await _logQueryService.RecordAuditAsync(
                $"来源 IP {ip} 访问密钥验证成功。",
                EventLogLevels.Info,
                "SYSTEM",
                EventLogCategories.Audit,
                ct).ConfigureAwait(false);

            return new AuthLoginResult(
                AuthLoginOutcome.Success,
                session.Token,
                session.ExpiresAt,
                0,
                null);
        }

        var (failureCount, lockedNow) = RecordFailedAttempt(ip, now);
        if (lockedNow)
        {
            var lockoutSeconds = (int)LockoutDuration.TotalSeconds;
            ApplicationLogMessages.AuthClientLocked(_logger, ip, lockoutSeconds, failureCount);
            await _logQueryService.RecordAuditAsync(
                $"来源 IP {ip} 连续 {failureCount} 次密钥校验失败，触发 {lockoutSeconds} 秒临时锁定。",
                EventLogLevels.Warn,
                "SYSTEM",
                EventLogCategories.Audit,
                ct).ConfigureAwait(false);

            return new AuthLoginResult(
                AuthLoginOutcome.Locked,
                null,
                null,
                lockoutSeconds,
                $"连续输错访问密钥 {MaxConsecutiveFailures} 次，已临时锁定 {lockoutSeconds} 秒。");
        }

        ApplicationLogMessages.AuthLoginFailed(_logger, ip, failureCount, MaxConsecutiveFailures);
        await _logQueryService.RecordAuditAsync(
            $"来源 IP {ip} 访问密钥校验失败（第 {failureCount}/{MaxConsecutiveFailures} 次）。",
            EventLogLevels.Warn,
            "SYSTEM",
            EventLogCategories.Audit,
            ct).ConfigureAwait(false);

        return new AuthLoginResult(
            AuthLoginOutcome.InvalidKey,
            null,
            null,
            0,
            $"访问密钥错误（剩余可尝试次数：{MaxConsecutiveFailures - failureCount}）。");
    }

    public async Task LogoutAsync(string? sessionToken, string clientIp, CancellationToken ct = default)
    {
        var ip = NormalizeClientIp(clientIp);
        if (!string.IsNullOrWhiteSpace(sessionToken))
        {
            _sessions.TryRemove(sessionToken, out _);
        }

        ApplicationLogMessages.AuthLogout(_logger, ip);
        await _logQueryService.RecordAuditAsync(
            $"来源 IP {ip} 已退出登录。",
            EventLogLevels.Info,
            "SYSTEM",
            EventLogCategories.Audit,
            ct).ConfigureAwait(false);
    }

    public async Task<AuthChangeKeyResult> ChangeKeyAsync(
        string currentKey,
        string newKey,
        string clientIp,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(newKey) || newKey.Length < MinAccessKeyLength)
        {
            return new AuthChangeKeyResult(
                AuthChangeKeyOutcome.InvalidNewKey,
                $"新访问密钥长度不能少于 {MinAccessKeyLength} 位且不能全为空白字符。");
        }

        var ip = NormalizeClientIp(clientIp);

        await _keyMutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var storedHash = await _settings.GetAsync(KeyHashSettingKey, ct).ConfigureAwait(false);
            var storedSalt = await _settings.GetAsync(KeySaltSettingKey, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(storedHash) || string.IsNullOrWhiteSpace(storedSalt))
            {
                return new AuthChangeKeyResult(
                    AuthChangeKeyOutcome.NotInitialized,
                    "系统尚未初始化访问密钥。");
            }

            if (!VerifyAccessKey(currentKey, storedHash, storedSalt))
            {
                await _logQueryService.RecordAuditAsync(
                    $"来源 IP {ip} 修改访问密钥失败：原密钥校验不通过。",
                    EventLogLevels.Warn,
                    "SYSTEM",
                    EventLogCategories.Audit,
                    ct).ConfigureAwait(false);

                return new AuthChangeKeyResult(
                    AuthChangeKeyOutcome.InvalidCurrentKey,
                    "当前访问密钥不正确。");
            }

            var (newHashBase64, newSaltBase64) = HashAccessKey(newKey);
            await _settings.SetAsync(KeySaltSettingKey, newSaltBase64, ct).ConfigureAwait(false);
            await _settings.SetAsync(KeyHashSettingKey, newHashBase64, ct).ConfigureAwait(false);
        }
        finally
        {
            _keyMutationGate.Release();
        }

        ApplicationLogMessages.AuthKeyChanged(_logger, ip);
        await _logQueryService.RecordAuditAsync(
            $"来源 IP {ip} 已成功修改系统访问密钥。",
            EventLogLevels.Info,
            "SYSTEM",
            EventLogCategories.Audit,
            ct).ConfigureAwait(false);

        return new AuthChangeKeyResult(AuthChangeKeyOutcome.Success, null);
    }

    public bool ValidateSession(string? sessionToken, out AuthSessionInfo? session)
    {
        if (string.IsNullOrWhiteSpace(sessionToken))
        {
            session = null;
            return false;
        }

        if (_sessions.TryGetValue(sessionToken, out var info))
        {
            if (info.ExpiresAt > DateTimeOffset.UtcNow)
            {
                session = info;
                return true;
            }

            _sessions.TryRemove(sessionToken, out _);
        }

        session = null;
        return false;
    }

    public int PurgeExpiredSessions()
    {
        var now = DateTimeOffset.UtcNow;
        var purged = 0;

        foreach (var pair in _sessions)
        {
            if (pair.Value.ExpiresAt <= now && _sessions.TryRemove(pair.Key, out _))
            {
                purged++;
            }
        }

        foreach (var pair in _failedAttempts)
        {
            var canRemove = false;
            lock (pair.Value.SyncRoot)
            {
                var lockExpired = !pair.Value.LockedUntil.HasValue || pair.Value.LockedUntil.Value <= now;
                var isStale = (now - pair.Value.LastFailedAt) >= StaleFailureWindow;
                if ((pair.Value.LockedUntil.HasValue && pair.Value.LockedUntil.Value <= now) ||
                    (lockExpired && isStale))
                {
                    canRemove = true;
                }
            }

            if (canRemove)
            {
                _failedAttempts.TryRemove(pair.Key, out _);
            }
        }

        return purged;
    }

    public void Dispose()
    {
        _keyMutationGate.Dispose();
    }

    private AuthSessionInfo IssueSession(string clientIp)
    {
        EnforceSessionHardCap();

        var tokenBytes = RandomNumberGenerator.GetBytes(SessionTokenByteLength);
        var token = Base64Url.EncodeToString(tokenBytes);
        CryptographicOperations.ZeroMemory(tokenBytes);

        var now = DateTimeOffset.UtcNow;
        var timeoutHours = _options.Value.SessionTimeoutHours > 0
            ? _options.Value.SessionTimeoutHours
            : 12;
        var session = new AuthSessionInfo(token, clientIp, now, now.AddHours(timeoutHours));
        _sessions[token] = session;
        return session;
    }

    private void EnforceSessionHardCap()
    {
        var maxSessions = Math.Max(10, _options.Value.MaxActiveSessions);
        if (_sessions.Count < maxSessions)
        {
            return;
        }

        lock (_evictLock)
        {
            if (_sessions.Count < maxSessions)
            {
                return;
            }

            PurgeExpiredSessions();
            if (_sessions.Count < maxSessions)
            {
                return;
            }

            var snapshot = _sessions.ToArray();
            if (snapshot.Length < maxSessions)
            {
                return;
            }

            Array.Sort(snapshot, static (a, b) => a.Value.CreatedAt.CompareTo(b.Value.CreatedAt));
            var toRemove = Math.Max(1, snapshot.Length - maxSessions + 1);
            for (var i = 0; i < toRemove && i < snapshot.Length; i++)
            {
                _sessions.TryRemove(snapshot[i].Key, out _);
            }
        }
    }

    private void EnforceTrackedIpHardCap(string incomingIp, DateTimeOffset now)
    {
        var maxIps = Math.Max(100, _options.Value.MaxTrackedAuthIps);
        if (_failedAttempts.ContainsKey(incomingIp) || _failedAttempts.Count < maxIps)
        {
            return;
        }

        lock (_evictLock)
        {
            if (_failedAttempts.ContainsKey(incomingIp) || _failedAttempts.Count < maxIps)
            {
                return;
            }

            // Phase 1: prune stale entries (> 10 minutes since last failure and lock expired).
            foreach (var pair in _failedAttempts)
            {
                var prunable = false;
                lock (pair.Value.SyncRoot)
                {
                    var lockExpired = !pair.Value.LockedUntil.HasValue || pair.Value.LockedUntil.Value <= now;
                    if (lockExpired && (now - pair.Value.LastFailedAt) >= StaleFailureWindow)
                    {
                        prunable = true;
                    }
                }

                if (prunable)
                {
                    _failedAttempts.TryRemove(pair.Key, out _);
                }
            }

            if (_failedAttempts.Count < maxIps)
            {
                return;
            }

            // Phase 2: still at/above hard cap -> evict oldest 25% by LastFailedAt.
            var snapshot = new List<(string Ip, DateTimeOffset LastFailedAt)>(_failedAttempts.Count);
            foreach (var pair in _failedAttempts)
            {
                DateTimeOffset lastFailed;
                lock (pair.Value.SyncRoot)
                {
                    lastFailed = pair.Value.LastFailedAt;
                }

                snapshot.Add((pair.Key, lastFailed));
            }

            if (snapshot.Count < maxIps)
            {
                return;
            }

            snapshot.Sort(static (a, b) => a.LastFailedAt.CompareTo(b.LastFailedAt));
            var minNeeded = snapshot.Count - maxIps + 1;
            var quarter = snapshot.Count / 4;
            var evictCount = Math.Max(1, Math.Max(minNeeded, quarter));

            for (var i = 0; i < evictCount && i < snapshot.Count; i++)
            {
                _failedAttempts.TryRemove(snapshot[i].Ip, out _);
            }
        }
    }

    private bool TryGetActiveLockoutSeconds(string clientIp, DateTimeOffset now, out int remainingSeconds)
    {
        remainingSeconds = 0;
        if (!_failedAttempts.TryGetValue(clientIp, out var state))
        {
            return false;
        }

        lock (state.SyncRoot)
        {
            if (!state.LockedUntil.HasValue)
            {
                return false;
            }

            if (now < state.LockedUntil.Value)
            {
                remainingSeconds = Math.Max(1, (int)Math.Ceiling((state.LockedUntil.Value - now).TotalSeconds));
                return true;
            }

            // Lockout window elapsed; reset counter cleanly.
            state.LockedUntil = null;
            state.ConsecutiveFailures = 0;
            return false;
        }
    }

    private (int FailureCount, bool LockedNow) RecordFailedAttempt(string clientIp, DateTimeOffset now)
    {
        EnforceTrackedIpHardCap(clientIp, now);

        var state = _failedAttempts.GetOrAdd(clientIp, static _ => new FailedAttemptState());
        lock (state.SyncRoot)
        {
            if (state.LockedUntil.HasValue && now >= state.LockedUntil.Value)
            {
                state.LockedUntil = null;
                state.ConsecutiveFailures = 0;
            }

            state.LastFailedAt = now;
            state.ConsecutiveFailures++;
            var lockedNow = false;
            if (state.ConsecutiveFailures >= MaxConsecutiveFailures)
            {
                state.LockedUntil = now.Add(LockoutDuration);
                lockedNow = true;
            }

            return (state.ConsecutiveFailures, lockedNow);
        }
    }

    private static (string HashBase64, string SaltBase64) HashAccessKey(string accessKey)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltByteLength);
        var keyBytes = Encoding.UTF8.GetBytes(accessKey);
        byte[]? derived = null;
        try
        {
            derived = Rfc2898DeriveBytes.Pbkdf2(
                keyBytes,
                salt,
                Pbkdf2Iterations,
                HashAlgorithmName.SHA256,
                HashByteLength);

            return (Convert.ToBase64String(derived), Convert.ToBase64String(salt));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
            CryptographicOperations.ZeroMemory(salt);
            if (derived is not null)
            {
                CryptographicOperations.ZeroMemory(derived);
            }
        }
    }

    private static bool VerifyAccessKey(string? candidateKey, string storedHashBase64, string storedSaltBase64)
    {
        if (string.IsNullOrEmpty(candidateKey))
        {
            return false;
        }

        byte[] storedHash;
        byte[] storedSalt;
        try
        {
            storedHash = Convert.FromBase64String(storedHashBase64);
            storedSalt = Convert.FromBase64String(storedSaltBase64);
        }
        catch (FormatException)
        {
            return false;
        }

        if (storedHash.Length == 0 || storedSalt.Length == 0)
        {
            return false;
        }

        var keyBytes = Encoding.UTF8.GetBytes(candidateKey);
        byte[]? derived = null;
        try
        {
            derived = Rfc2898DeriveBytes.Pbkdf2(
                keyBytes,
                storedSalt,
                Pbkdf2Iterations,
                HashAlgorithmName.SHA256,
                storedHash.Length);

            return CryptographicOperations.FixedTimeEquals(derived, storedHash);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
            CryptographicOperations.ZeroMemory(storedHash);
            CryptographicOperations.ZeroMemory(storedSalt);
            if (derived is not null)
            {
                CryptographicOperations.ZeroMemory(derived);
            }
        }
    }

    private static string NormalizeClientIp(string? clientIp) =>
        string.IsNullOrWhiteSpace(clientIp) ? "unknown" : clientIp.Trim();

    private sealed class FailedAttemptState
    {
        public Lock SyncRoot { get; } = new();
        public int ConsecutiveFailures { get; set; }
        public DateTimeOffset LastFailedAt { get; set; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? LockedUntil { get; set; }
    }
}
