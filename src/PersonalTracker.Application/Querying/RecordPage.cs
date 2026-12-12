namespace PersonalTracker.Application.Querying;

public sealed record RecordPage(
    IReadOnlyList<TrackerRecord> Items, int Total, int Page, int PageSize);
