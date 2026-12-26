using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Ports;
using ReaderCollector.Host.Contracts;
using ReaderCollector.Host.Serialization;
using Xunit;

namespace ReaderCollector.Integration.Tests;

public sealed class DeviceTraceTypeTests
{
    private static readonly DeviceUpsertModel Device = new()
    {
        DeviceId = "TRACE_01",
        DeviceName = "Trace reader",
        Host = "127.0.0.1",
        IsEnabled = false
    };

    [Fact]
    public async Task CreateAndEdit_DefaultMissingTraceType_NormalizeCase_AndRejectOtherValues()
    {
        await using var host = await TestHostHarness.StartAsync();
        await host.InitializeAuthAsync();
        var json = HostJsonContext.Default;

        using var invalidCreate = await host.PostJsonAsync("/api/devices",
            Device with { TraceType = "Other" }, json.DeviceUpsertModel);
        Assert.Equal(HttpStatusCode.BadRequest, invalidCreate.StatusCode);

        // A client predating traceType omits the property entirely.
        using var body = new StringContent("""
            {"deviceId":"TRACE_01","deviceName":"Trace reader","host":"127.0.0.1","port":4321,"isEnabled":false}
            """, Encoding.UTF8, "application/json");
        using var created = await host.Client.PostAsync("/api/devices", body);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("TrackIn", (await TestHostHarness.ReadJsonAsync(created, json.DeviceSnapshot))?.TraceType);

        using var edited = await host.PutJsonAsync("/api/devices/TRACE_01",
            Device with { TraceType = "  tRaCkOuT  " }, json.DeviceUpsertModel);
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        Assert.Equal("TrackOut", (await TestHostHarness.ReadJsonAsync(edited, json.DeviceSnapshot))?.TraceType);

        using var invalidEdit = await host.PutJsonAsync("/api/devices/TRACE_01",
            Device with { TraceType = "Track Out" }, json.DeviceUpsertModel);
        Assert.Equal(HttpStatusCode.BadRequest, invalidEdit.StatusCode);
        var error = await TestHostHarness.ReadJsonAsync(invalidEdit, json.ApiErrorResponse);
        Assert.NotNull(error);
        Assert.Contains("TrackIn", error.Error, StringComparison.Ordinal);
        Assert.Contains("TrackOut", error.Error, StringComparison.Ordinal);
        var unchanged = await host.GetJsonAsync("/api/devices/TRACE_01", json.DeviceSnapshot);
        Assert.Equal("TrackOut", unchanged.TraceType);
    }

    [Fact]
    public async Task Import_ReportsInvalidRows_AndExportsCanonicalTraceTypes()
    {
        await using var host = await TestHostHarness.StartAsync();
        await host.InitializeAuthAsync();
        var json = HostJsonContext.Default;
        using var created = await host.PostJsonAsync("/api/devices",
            Device with { TraceType = " \t " }, json.DeviceUpsertModel);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("TrackIn", (await TestHostHarness.ReadJsonAsync(created, json.DeviceSnapshot))?.TraceType);

        var request = new ImportDevicesRequest([
            Device with { TraceType = "trackout" },
            Device with { DeviceId = "TRACE_02", TraceType = "  TRACKIN " },
            Device with { DeviceId = "TRACE_03", TraceType = "Pass" },
            Device with { TraceType = "TrackOutX" }
        ], OverwriteExisting: true);
        using var imported = await host.PostJsonAsync("/api/devices/import", request, json.ImportDevicesRequest);
        Assert.Equal(HttpStatusCode.OK, imported.StatusCode);
        var result = await TestHostHarness.ReadJsonAsync(imported, json.DeviceImportResult);
        Assert.NotNull(result);
        Assert.Equal(1, result.Imported);
        Assert.Equal(1, result.Updated);
        Assert.Equal(2, result.Failed);
        Assert.Collection(result.Errors,
            error => Assert.Contains("TRACE_03", error, StringComparison.Ordinal),
            error => Assert.Contains("TRACE_01", error, StringComparison.Ordinal));

        var exported = await host.GetJsonAsync("/api/devices/export", json.ListDeviceConfig);
        Assert.Collection(exported.OrderBy(d => d.DeviceId, StringComparer.Ordinal),
            device => Assert.Equal(("TRACE_01", "TrackOut"), (device.DeviceId, device.TraceType)),
            device => Assert.Equal(("TRACE_02", "TrackIn"), (device.DeviceId, device.TraceType)));
    }

    [Fact]
    public async Task LegacyTraceType_SurvivesStartupAndEnableDisableWithoutRewriting()
    {
        await using var reader = await VirtualTcpReaderServer.StartNewAsync();
        var root = Directory.CreateTempSubdirectory("rc-trace-").FullName;
        try
        {
            await using (var seed = await TestHostHarness.StartAsync(existingTempRoot: root, deleteTempRootOnDispose: false))
            {
                var repository = seed.App.Services.GetRequiredService<IDeviceRepository>();
                await repository.InsertAsync(new DeviceConfig
                {
                    DeviceId = Device.DeviceId,
                    DeviceName = Device.DeviceName,
                    Host = Device.Host,
                    Port = reader.Port,
                    IsEnabled = false,
                    TraceType = "LegacyValue"
                });
            }

            await using var host = await TestHostHarness.StartAsync(existingTempRoot: root, deleteTempRootOnDispose: false);
            await host.InitializeAuthAsync();
            var json = HostJsonContext.Default;
            var snapshot = await host.GetJsonAsync("/api/devices/TRACE_01", json.DeviceSnapshot);
            Assert.Equal("LegacyValue", snapshot.TraceType);
            foreach (var action in new[] { "enable", "disable" })
            {
                using var toggled = await host.Client.PostAsync($"/api/devices/TRACE_01/{action}", content: null);
                Assert.Equal(HttpStatusCode.OK, toggled.StatusCode);
                var updated = await TestHostHarness.ReadJsonAsync(toggled, json.DeviceSnapshot);
                Assert.NotNull(updated);
                Assert.Equal(action == "enable", updated.IsEnabled);
                Assert.Equal("LegacyValue", updated.TraceType);
            }
            var exported = await host.GetJsonAsync("/api/devices/export", json.ListDeviceConfig);
            Assert.Equal("LegacyValue", Assert.Single(exported).TraceType);
        }
        finally
        {
            TestHostHarness.DeleteDirectorySafe(root);
        }
    }
}
