namespace WTT_BundleMaster.Services;

public sealed class FileSearcherService
{
    public record Match(string BundlePath, AssetRemap Asset);

    public List<Match> Search(RemapIndex map, string query, int limit)
    {
        var token = query.Trim();
        if (token.Length == 0) return [];
        var byId = long.TryParse(token, out var id);
        var matches = from entry in map.Entries
                      from asset in entry.AssetRemaps
                      where asset.AssetName?.Contains(token, StringComparison.OrdinalIgnoreCase) == true ||
                            (byId && (asset.OldPathId == id || asset.NewPathId == id))
                      select new Match(entry.OriginalBundlePath, asset);
        return matches.Take(limit).ToList();
    }
}
