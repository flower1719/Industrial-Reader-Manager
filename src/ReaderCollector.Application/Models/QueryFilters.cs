namespace ReaderCollector.Application.Models;

public sealed record BarcodeQueryFilter
{
    public string? NetworkZone { get; init; }
    public string? DeviceId { get; init; }
    public string? Keyword { get; init; }
    public bool? IsNoRead { get; init; }
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;

    public int EffectivePage => Page < 1 ? 1 : Page;

    public int EffectivePageSize => PageSize switch
    {
        < 1 => 50,
        > 500 => 500,
        _ => PageSize
    };
}

public sealed record EventLogQueryFilter
{
    public string? NetworkZone { get; init; }
    public string? DeviceId { get; init; }
    public string? Category { get; init; }
    public string? Level { get; init; }
    public string? Keyword { get; init; }
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;

    public int EffectivePage => Page < 1 ? 1 : Page;

    public int EffectivePageSize => PageSize switch
    {
        < 1 => 50,
        > 500 => 500,
        _ => PageSize
    };
}
