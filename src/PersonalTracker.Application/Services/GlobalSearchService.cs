namespace PersonalTracker.Application.Services;

public sealed class GlobalSearchService(
    ICurrentUser user,
    ICollectionRepository collections,
    IRecordRepository recordRepository,
    IRecordService records) : IGlobalSearchService
{
    private const int MinimumQueryLength = 2;
    private const int ResultsPerCollection = 5;
    private const int MaximumResults = 30;

    public async Task<GlobalSearchResultDto> SearchAsync(string? query, CancellationToken ct)
    {
        var search = query?.Trim();
        if (string.IsNullOrEmpty(search) || search.Length < MinimumQueryLength)
            return new GlobalSearchResultDto([]);

        var stats = (await recordRepository.GetStatsAsync(user.Id, ct))
            .ToDictionary(item => item.CollectionId);
        var searchableCollections = (await collections.ListAsync(user.Id, ct))
            .Where(collection => stats.TryGetValue(collection.Id, out var item) && item.RecordCount > 0)
            .OrderByDescending(collection =>
                stats.TryGetValue(collection.Id, out var item) && item.LastActivityAt > collection.UpdatedAt
                    ? item.LastActivityAt
                    : collection.UpdatedAt);

        var results = new List<GlobalSearchRecordDto>(MaximumResults);
        foreach (var collection in searchableCollections)
        {
            if (results.Count == MaximumResults) break;

            var pageSize = Math.Min(ResultsPerCollection, MaximumResults - results.Count);
            var matchingRecords = await records.ListAsync(collection.Id, new RecordQuery
            {
                Search = search,
                Page = 1,
                PageSize = pageSize
            }, ct);

            results.AddRange(matchingRecords.Items.Select(record => new GlobalSearchRecordDto(
                collection.Id,
                collection.Name,
                collection.Icon,
                TitleFieldPicker.Pick(collection.Fields.ToList())?.Key,
                record)));
        }

        return new GlobalSearchResultDto(results);
    }
}
