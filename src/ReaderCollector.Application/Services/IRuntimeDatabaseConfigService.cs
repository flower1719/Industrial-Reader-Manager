using ReaderCollector.Application.Models;

namespace ReaderCollector.Application.Services;

public interface IRuntimeDatabaseConfigService
{
    RuntimeDatabaseConfig Current { get; }

    Task InitializeAsync(CancellationToken ct = default);

    DatabaseConfigView GetCurrentView();

    RuntimeDatabaseConfig BuildDraftForTest(DatabaseConfigUpdateModel? draft);

    Task<DatabaseConfigView> UpdateAsync(
        DatabaseConfigUpdateModel update,
        string operatorIp = "system",
        CancellationToken ct = default);
}
