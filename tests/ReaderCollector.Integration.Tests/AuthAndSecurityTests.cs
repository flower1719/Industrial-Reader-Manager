using System.Net;
using Microsoft.Extensions.DependencyInjection;
using ReaderCollector.Application.Options;
using ReaderCollector.Host.Contracts;
using ReaderCollector.Host.Security;
using ReaderCollector.Host.Serialization;
using Xunit;

namespace ReaderCollector.Integration.Tests;

public sealed class AuthAndSecurityTests
{
    [Fact]
    public async Task UnauthenticatedProtectedEndpoints_Return401_AndPublicAssetsReturn200()
    {
        await using var harness = await TestHostHarness.StartAsync();

        // Protected endpoints must reject unauthenticated calls with 401.
        foreach (var protectedPath in new[] { "/api/devices", "/api/logs/barcodes", "/api/logs/stream" })
        {
            using var resp = await harness.AnonymousClient.GetAsync(protectedPath);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        // Public embedded UI assets and health endpoint must return 200 with zero external CDN dependencies.
        using (var indexResp = await harness.AnonymousClient.GetAsync("/"))
        {
            Assert.Equal(HttpStatusCode.OK, indexResp.StatusCode);
            Assert.Contains("text/html", indexResp.Content.Headers.ContentType?.MediaType, StringComparison.OrdinalIgnoreCase);
            var html = await indexResp.Content.ReadAsStringAsync();
            Assert.False(string.IsNullOrWhiteSpace(html));
            Assert.Contains("<html", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("https://cdn.", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("cdnjs.cloudflare.com", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("unpkg.com", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("fonts.googleapis.com", html, StringComparison.OrdinalIgnoreCase);
        }

        using (var cssResp = await harness.AnonymousClient.GetAsync("/styles.css"))
        {
            Assert.Equal(HttpStatusCode.OK, cssResp.StatusCode);
            Assert.Contains("text/css", cssResp.Content.Headers.ContentType?.MediaType, StringComparison.OrdinalIgnoreCase);
            var css = await cssResp.Content.ReadAsStringAsync();
            Assert.False(string.IsNullOrWhiteSpace(css));
            Assert.DoesNotContain("https://", css, StringComparison.OrdinalIgnoreCase);
        }

        using (var jsResp = await harness.AnonymousClient.GetAsync("/app.js"))
        {
            Assert.Equal(HttpStatusCode.OK, jsResp.StatusCode);
            Assert.Contains("javascript", jsResp.Content.Headers.ContentType?.MediaType, StringComparison.OrdinalIgnoreCase);
            var js = await jsResp.Content.ReadAsStringAsync();
            Assert.False(string.IsNullOrWhiteSpace(js));
            Assert.DoesNotContain("https://cdn.", js, StringComparison.OrdinalIgnoreCase);
        }

        using (var healthResp = await harness.AnonymousClient.GetAsync("/api/health"))
        {
            Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);
            var health = await TestHostHarness.ReadJsonAsync(healthResp, HostJsonContext.Default.SystemHealthSnapshot);
            Assert.NotNull(health);
            Assert.True(health.DatabaseHealthy);
        }
    }

    [Fact]
    public async Task AuthInit_Logout_AndBruteForceLockout_WorkEndToEnd()
    {
        await using var harness = await TestHostHarness.StartAsync();

        // 1. Fresh instance starts uninitialized.
        var initialStatus = await harness.GetJsonAsync(
            "/api/auth/status",
            HostJsonContext.Default.AuthStatusResult,
            harness.AnonymousClient);
        Assert.False(initialStatus.Initialized);
        Assert.False(initialStatus.Authenticated);
        using (var statusResponse = await harness.AnonymousClient.GetAsync("/api/auth/status"))
        {
            Assert.True(statusResponse.Headers.CacheControl?.NoStore);
        }

        // 2. First POST /api/auth/init succeeds and issues HttpOnly rc_session cookie.
        var accessKey = Guid.NewGuid().ToString("N");
        using (var initResp = await harness.PostJsonAsync(
            "/api/auth/init",
            new AuthKeyRequest(accessKey),
            HostJsonContext.Default.AuthKeyRequest))
        {
            Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);
            Assert.True(initResp.Headers.CacheControl?.NoStore);

            var setCookies = initResp.Headers.TryGetValues("Set-Cookie", out var cookieValues)
                ? cookieValues.ToArray()
                : Array.Empty<string>();
            var sessionSetCookie = Assert.Single(
                setCookies,
                header => header.StartsWith($"{SessionAuthMiddleware.SessionCookieName}=", StringComparison.Ordinal));
            Assert.Contains("httponly", sessionSetCookie, StringComparison.OrdinalIgnoreCase);

            var initPayload = await TestHostHarness.ReadJsonAsync(initResp, HostJsonContext.Default.AuthLoginResponse);
            Assert.NotNull(initPayload);
            Assert.True(initPayload.Authenticated);
            Assert.NotNull(initPayload.ExpiresAt);
        }

        var capturedCookie = harness.CookieContainer
            .GetCookies(harness.BaseUri)[SessionAuthMiddleware.SessionCookieName];
        Assert.NotNull(capturedCookie);
        var originalSessionToken = capturedCookie.Value;
        Assert.False(string.IsNullOrWhiteSpace(originalSessionToken));

        // Authenticated request succeeds.
        using (var authedDevicesResp = await harness.Client.GetAsync("/api/devices"))
        {
            Assert.Equal(HttpStatusCode.OK, authedDevicesResp.StatusCode);
        }

        // 3. Second POST /api/auth/init must return 409 Conflict.
        using (var secondInitResp = await harness.PostJsonAsync(
            "/api/auth/init",
            new AuthKeyRequest(Guid.NewGuid().ToString("N")),
            HostJsonContext.Default.AuthKeyRequest))
        {
            Assert.Equal(HttpStatusCode.Conflict, secondInitResp.StatusCode);
        }

        // 4. Logout invalidates cookie and server-side session token.
        using (var logoutResp = await harness.Client.PostAsync("/api/auth/logout", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, logoutResp.StatusCode);
        }

        using (var afterLogoutResp = await harness.Client.GetAsync("/api/devices"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, afterLogoutResp.StatusCode);
        }

        // Replaying the old session token explicitly must also fail with 401.
        using (var replayReq = new HttpRequestMessage(HttpMethod.Get, "/api/devices"))
        {
            replayReq.Headers.Add("Cookie", $"{SessionAuthMiddleware.SessionCookieName}={originalSessionToken}");
            using var replayResp = await harness.AnonymousClient.SendAsync(replayReq);
            Assert.Equal(HttpStatusCode.Unauthorized, replayResp.StatusCode);
        }

        // 5. Wrong key returns 401 on attempts 1..4; 5th consecutive wrong attempt returns 429 with retryAfterSeconds > 0.
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            using var failResp = await harness.LoginAsync($"WrongKey-{attempt}", harness.AnonymousClient);
            Assert.Equal(HttpStatusCode.Unauthorized, failResp.StatusCode);
        }

        using (var lockoutResp = await harness.LoginAsync("WrongKey-5", harness.AnonymousClient))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, lockoutResp.StatusCode);

            var errorBody = await TestHostHarness.ReadJsonAsync(lockoutResp, HostJsonContext.Default.ApiErrorResponse);
            Assert.NotNull(errorBody);
            Assert.True(
                errorBody.RetryAfterSeconds.HasValue && errorBody.RetryAfterSeconds.Value > 0,
                $"Expected retryAfterSeconds > 0, got {errorBody.RetryAfterSeconds}.");

            Assert.True(lockoutResp.Headers.TryGetValues("Retry-After", out var retryHeaderValues));
            Assert.True(int.TryParse(retryHeaderValues.FirstOrDefault(), out var retryHeaderSeconds) && retryHeaderSeconds > 0);
        }

        // While locked, even submitting the valid key must stay blocked with 429.
        using (var lockedValidResp = await harness.LoginAsync(accessKey, harness.AnonymousClient))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, lockedValidResp.StatusCode);
        }
    }

    [Fact]
    public async Task ValidLogin_AndChangeKey_OldKeyRejectedAndNewKeyAccepted()
    {
        var initialKey = Guid.NewGuid().ToString("N");
        var updatedKey = Guid.NewGuid().ToString("N");

        await using var harness = await TestHostHarness.StartAsync(builder =>
        {
            builder.Services.Configure<CollectorOptions>(options =>
            {
                options.InitialAccessKey = initialKey;
            });
        });

        // Verify initialized from config.
        var statusBeforeLogin = await harness.GetJsonAsync(
            "/api/auth/status",
            HostJsonContext.Default.AuthStatusResult,
            harness.AnonymousClient);
        Assert.True(statusBeforeLogin.Initialized);
        Assert.False(statusBeforeLogin.Authenticated);

        // Login with valid initial key succeeds.
        using (var loginResp = await harness.LoginAsync(initialKey))
        {
            Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);
            var payload = await TestHostHarness.ReadJsonAsync(loginResp, HostJsonContext.Default.AuthLoginResponse);
            Assert.NotNull(payload);
            Assert.True(payload.Authenticated);
        }

        // Changing key with wrong currentKey must fail with 401.
        using (var badChangeResp = await harness.PutJsonAsync(
            "/api/auth/key",
            new ChangeKeyRequest("NotTheCurrentKey", updatedKey),
            HostJsonContext.Default.ChangeKeyRequest))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, badChangeResp.StatusCode);
        }

        // Changing key with correct currentKey succeeds.
        using (var changeResp = await harness.PutJsonAsync(
            "/api/auth/key",
            new ChangeKeyRequest(initialKey, updatedKey),
            HostJsonContext.Default.ChangeKeyRequest))
        {
            Assert.Equal(HttpStatusCode.OK, changeResp.StatusCode);
        }

        // Logout and verify old key fails (401) while new key logs in cleanly (200).
        using (var logoutResp = await harness.Client.PostAsync("/api/auth/logout", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, logoutResp.StatusCode);
        }

        using (var oldKeyResp = await harness.LoginAsync(initialKey))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, oldKeyResp.StatusCode);
        }

        using (var newKeyResp = await harness.LoginAsync(updatedKey))
        {
            Assert.Equal(HttpStatusCode.OK, newKeyResp.StatusCode);
            var loginPayload = await TestHostHarness.ReadJsonAsync(newKeyResp, HostJsonContext.Default.AuthLoginResponse);
            Assert.NotNull(loginPayload);
            Assert.True(loginPayload.Authenticated);
        }

        using (var protectedResp = await harness.Client.GetAsync("/api/devices"))
        {
            Assert.Equal(HttpStatusCode.OK, protectedResp.StatusCode);
        }
    }

    [Fact]
    public async Task IpWhitelist_BlocksNonMatchingSubnet_With403()
    {
        await using var harness = await TestHostHarness.StartAsync(builder =>
        {
            builder.Services.Configure<CollectorOptions>(options =>
            {
                options.AllowedClientCidrs = ["192.0.2.0/24"];
            });
        });

        foreach (var path in new[] { "/api/health", "/api/auth/status", "/" })
        {
            using var resp = await harness.AnonymousClient.GetAsync(path);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }
    }

    [Fact]
    public async Task IpWhitelist_AllowsLoopbackSubnet_With200()
    {
        await using var harness = await TestHostHarness.StartAsync(builder =>
        {
            builder.Services.Configure<CollectorOptions>(options =>
            {
                options.AllowedClientCidrs = ["127.0.0.0/8"];
            });
        });

        foreach (var path in new[] { "/api/health", "/api/auth/status", "/" })
        {
            using var resp = await harness.AnonymousClient.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
    }
}
