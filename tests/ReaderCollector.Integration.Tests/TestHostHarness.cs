using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Options;
using ReaderCollector.Host;
using ReaderCollector.Host.Contracts;
using ReaderCollector.Host.Serialization;

namespace ReaderCollector.Integration.Tests;

public sealed class TestHostHarness : IAsyncDisposable
{
    private readonly List<HttpClient> _extraClients = new();
    private readonly bool _deleteTempRootOnDispose;
    private bool _disposed;

    private TestHostHarness(
        string tempRoot,
        bool deleteTempRootOnDispose,
        string dataDirectory,
        string logsDirectory,
        string fallbackDirectory,
        string sqlServerFallbackDirectory,
        string configDirectory,
        string databasePath,
        WebApplication app,
        Uri baseUri,
        CookieContainer cookieContainer,
        HttpClient client,
        HttpClient anonymousClient)
    {
        TempRoot = tempRoot;
        _deleteTempRootOnDispose = deleteTempRootOnDispose;
        DataDirectory = dataDirectory;
        LogsDirectory = logsDirectory;
        FallbackDirectory = fallbackDirectory;
        SqlServerFallbackDirectory = sqlServerFallbackDirectory;
        ConfigDirectory = configDirectory;
        DatabasePath = databasePath;
        App = app;
        BaseUri = baseUri;
        CookieContainer = cookieContainer;
        Client = client;
        AnonymousClient = anonymousClient;
    }

    public string TempRoot { get; }
    public string DataDirectory { get; }
    public string LogsDirectory { get; }
    public string FallbackDirectory { get; }
    public string SqlServerFallbackDirectory { get; }
    public string ConfigDirectory { get; }
    public string DatabasePath { get; }
    public WebApplication App { get; }
    public Uri BaseUri { get; }
    public CookieContainer CookieContainer { get; }
    public HttpClient Client { get; }
    public HttpClient AnonymousClient { get; }

    public static async Task<TestHostHarness> StartAsync(
        Action<WebApplicationBuilder>? configureBuilder = null,
        CancellationToken ct = default,
        string[]? extraArgs = null,
        string? existingTempRoot = null,
        bool deleteTempRootOnDispose = true)
    {
        var tempRoot = string.IsNullOrWhiteSpace(existingTempRoot)
            ? Path.Combine(Path.GetTempPath(), $"rc-itest-{Guid.NewGuid():N}")
            : existingTempRoot;
        var dataDir = Path.Combine(tempRoot, "data");
        var logsDir = Path.Combine(tempRoot, "logs");
        var fallbackDir = Path.Combine(tempRoot, "fallback");
        var sqlServerFallbackDir = Path.Combine(tempRoot, "fallback_sqlserver");
        var configDir = Path.Combine(tempRoot, "config");
        var dbPath = Path.Combine(dataDir, "collector.db");

        Directory.CreateDirectory(tempRoot);
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(logsDir);
        Directory.CreateDirectory(fallbackDir);
        Directory.CreateDirectory(sqlServerFallbackDir);
        Directory.CreateDirectory(configDir);

        var cliArgs = new List<string>
        {
            "--urls=http://127.0.0.1:0",
            "--Collector:IngestDedupWindowSeconds=0",
            "--SqlServerSink:Enabled=false"
        };
        if (extraArgs is { Length: > 0 })
        {
            cliArgs.AddRange(extraArgs);
        }

        WebApplication? app = null;
        try
        {
            app = ReaderCollectorApp.Build(
                cliArgs.ToArray(),
                builder =>
                {
                    builder.WebHost.UseUrls("http://127.0.0.1:0");
                    builder.Logging.ClearProviders();

                    builder.Services.Configure<CollectorOptions>(options =>
                    {
                        options.BaseDirectory = tempRoot;
                        options.DataDirectory = dataDir;
                        options.LogsDirectory = logsDir;
                        options.FallbackDirectory = fallbackDir;
                        options.ConfigDirectory = configDir;
                        options.DatabasePath = dbPath;
                        options.AllowedClientCidrs = Array.Empty<string>();
                        options.InitialAccessKey = string.Empty;
                        options.BatchFlushIntervalMs = 50;
                    });

                    builder.Services.Configure<SqlServerSinkOptions>(options =>
                    {
                        options.FallbackDirectory = sqlServerFallbackDir;
                    });

                    configureBuilder?.Invoke(builder);
                });

            await app.StartAsync(ct).ConfigureAwait(false);

            var server = app.Services.GetRequiredService<IServer>();
            var addressesFeature = server.Features.Get<IServerAddressesFeature>()
                ?? throw new InvalidOperationException("Kestrel IServerAddressesFeature is unavailable.");
            var boundAddress = addressesFeature.Addresses.FirstOrDefault()
                ?? throw new InvalidOperationException("Kestrel failed to bind an ephemeral address.");

            var baseUri = new Uri(boundAddress.EndsWith('/') ? boundAddress : boundAddress + "/");

            var cookieContainer = new CookieContainer();
            var authHandler = new SocketsHttpHandler
            {
                CookieContainer = cookieContainer,
                UseCookies = true,
                UseProxy = false,
                AutomaticDecompression = DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            };
            var client = new HttpClient(authHandler, disposeHandler: true)
            {
                BaseAddress = baseUri,
                Timeout = TimeSpan.FromSeconds(30)
            };

            var anonHandler = new SocketsHttpHandler
            {
                UseCookies = false,
                UseProxy = false,
                AutomaticDecompression = DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            };
            var anonymousClient = new HttpClient(anonHandler, disposeHandler: true)
            {
                BaseAddress = baseUri,
                Timeout = TimeSpan.FromSeconds(30)
            };

            return new TestHostHarness(
                tempRoot,
                deleteTempRootOnDispose,
                dataDir,
                logsDir,
                fallbackDir,
                sqlServerFallbackDir,
                configDir,
                dbPath,
                app,
                baseUri,
                cookieContainer,
                client,
                anonymousClient);
        }
        catch
        {
            if (app is not null)
            {
                try
                {
                    await app.StopAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore cleanup error during failed startup.
                }

                await app.DisposeAsync().ConfigureAwait(false);
            }

            if (deleteTempRootOnDispose)
            {
                DeleteDirectorySafe(tempRoot);
            }

            throw;
        }
    }

    public HttpClient CreateExtraClient(bool shareCookies = true, TimeSpan? timeout = null)
    {
        var handler = new SocketsHttpHandler
        {
            UseCookies = shareCookies,
            UseProxy = false,
            CookieContainer = shareCookies ? CookieContainer : new CookieContainer(),
            AutomaticDecompression = DecompressionMethods.All
        };

        var httpClient = new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = BaseUri,
            Timeout = timeout ?? TimeSpan.FromSeconds(30)
        };

        lock (_extraClients)
        {
            _extraClients.Add(httpClient);
        }

        return httpClient;
    }

    public async Task<AuthLoginResponse> InitializeAuthAsync(
        string? accessKey = null,
        CancellationToken ct = default)
    {
        using var response = await PostJsonAsync(
            "/api/auth/init",
            new AuthKeyRequest(accessKey ?? Guid.NewGuid().ToString("N")),
            HostJsonContext.Default.AuthKeyRequest,
            Client,
            ct).ConfigureAwait(false);

        if (response.StatusCode != HttpStatusCode.OK)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new InvalidOperationException(
                $"POST /api/auth/init failed with {(int)response.StatusCode} ({response.StatusCode}): {body}");
        }

        var result = await ReadJsonAsync(response, HostJsonContext.Default.AuthLoginResponse, ct)
            .ConfigureAwait(false);
        return result ?? throw new InvalidOperationException("Auth init returned null JSON payload.");
    }

    public Task<HttpResponseMessage> LoginAsync(
        string accessKey,
        HttpClient? client = null,
        CancellationToken ct = default) =>
        PostJsonAsync(
            "/api/auth/login",
            new AuthKeyRequest(accessKey),
            HostJsonContext.Default.AuthKeyRequest,
            client ?? Client,
            ct);

    public async Task<T> GetJsonAsync<T>(
        string requestUri,
        JsonTypeInfo<T> typeInfo,
        HttpClient? client = null,
        CancellationToken ct = default)
    {
        var http = client ?? Client;
        using var response = await http.GetAsync(requestUri, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new HttpRequestException(
                $"GET {requestUri} failed with {(int)response.StatusCode} ({response.StatusCode}): {body}",
                null,
                response.StatusCode);
        }

        var value = await ReadJsonAsync(response, typeInfo, ct).ConfigureAwait(false);
        return value ?? throw new InvalidOperationException($"GET {requestUri} returned null JSON.");
    }

    public Task<HttpResponseMessage> PostJsonAsync<TRequest>(
        string requestUri,
        TRequest payload,
        JsonTypeInfo<TRequest> typeInfo,
        HttpClient? client = null,
        CancellationToken ct = default)
    {
        var http = client ?? Client;
        var content = CreateJsonContent(payload, typeInfo);
        return http.PostAsync(requestUri, content, ct);
    }

    public Task<HttpResponseMessage> PutJsonAsync<TRequest>(
        string requestUri,
        TRequest payload,
        JsonTypeInfo<TRequest> typeInfo,
        HttpClient? client = null,
        CancellationToken ct = default)
    {
        var http = client ?? Client;
        var content = CreateJsonContent(payload, typeInfo);
        return http.PutAsync(requestUri, content, ct);
    }

    public static StringContent CreateJsonContent<T>(T payload, JsonTypeInfo<T> typeInfo)
    {
        var json = JsonSerializer.Serialize(payload, typeInfo);
        return new StringContent(json, Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
    }

    public static async Task<T?> ReadJsonAsync<T>(
        HttpResponseMessage response,
        JsonTypeInfo<T> typeInfo,
        CancellationToken ct = default)
    {
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, typeInfo);
    }

    public async Task<List<BarcodeRecord>> GetAllBarcodesAsync(
        string? deviceId = null,
        string? networkZone = null,
        CancellationToken ct = default)
    {
        var results = new List<BarcodeRecord>();
        var page = 1;
        const int pageSize = 500;

        while (true)
        {
            var sb = new StringBuilder($"/api/logs/barcodes?page={page}&pageSize={pageSize}");
            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                sb.Append("&deviceId=").Append(Uri.EscapeDataString(deviceId));
            }

            if (!string.IsNullOrWhiteSpace(networkZone))
            {
                sb.Append("&networkZone=").Append(Uri.EscapeDataString(networkZone));
            }

            var paged = await GetJsonAsync(
                sb.ToString(),
                HostJsonContext.Default.PagedResultBarcodeRecord,
                Client,
                ct).ConfigureAwait(false);

            results.AddRange(paged.Items);

            if (results.Count >= paged.TotalCount || paged.Items.Count == 0)
            {
                break;
            }

            page++;
        }

        return results;
    }

    public static async Task WaitUntilAsync(
        Func<Task<bool>> condition,
        TimeSpan timeout,
        int pollIntervalMs = 50,
        string? failureMessage = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            if (await condition().ConfigureAwait(false))
            {
                return;
            }

            await Task.Delay(pollIntervalMs, ct).ConfigureAwait(false);
        }

        if (await condition().ConfigureAwait(false))
        {
            return;
        }

        throw new TimeoutException(
            failureMessage ?? $"Condition was not satisfied within {timeout.TotalSeconds:F1}s.");
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        Client.Dispose();
        AnonymousClient.Dispose();

        lock (_extraClients)
        {
            foreach (var extra in _extraClients)
            {
                extra.Dispose();
            }

            _extraClients.Clear();
        }

        try
        {
            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await App.StopAsync(stopCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Ignore shutdown timeouts during test teardown.
        }

        try
        {
            await App.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Ignore dispose errors during test teardown.
        }

        if (_deleteTempRootOnDispose)
        {
            DeleteDirectorySafe(TempRoot);
        }
    }

    public static void ClearReadOnlyAttributes(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(rootPath, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var attrs = File.GetAttributes(file);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                    }
                }
                catch
                {
                    // Best effort cleanup.
                }
            }

            foreach (var dir in Directory.EnumerateDirectories(rootPath, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var attrs = File.GetAttributes(dir);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(dir, attrs & ~FileAttributes.ReadOnly);
                    }
                }
                catch
                {
                    // Best effort cleanup.
                }
            }

            var rootAttrs = File.GetAttributes(rootPath);
            if ((rootAttrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(rootPath, rootAttrs & ~FileAttributes.ReadOnly);
            }
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    public static void DeleteDirectorySafe(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
        {
            return;
        }

        for (var attempt = 0; attempt < 15; attempt++)
        {
            ClearReadOnlyAttributes(rootPath);
            try
            {
                Directory.Delete(rootPath, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
        }
    }
}
