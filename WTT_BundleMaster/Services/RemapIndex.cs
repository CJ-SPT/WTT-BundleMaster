using System.IO;

namespace WTT_BundleMaster;

public sealed class RemapIndex
{
    private readonly Dictionary<string, Dependency> _byCab = new(StringComparer.OrdinalIgnoreCase);
    public int Count { get; }
    internal IReadOnlyList<BundleRemapEntry> Entries { get; }

    public RemapIndex(IReadOnlyList<BundleRemapEntry> entries)
    {
        Entries = entries;
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.OldCabId) || string.IsNullOrWhiteSpace(entry.NewCabId))
                throw new InvalidDataException("Missing CAB ID.");

            if (!_byCab.TryGetValue(entry.OldCabId, out var dependency))
                _byCab.Add(entry.OldCabId, dependency = new Dependency(entry.OldCabId, entry.NewCabId));
            if (!dependency.NewCab.Equals(entry.NewCabId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Conflicting target CABs for {entry.OldCabId}.");

            foreach (var asset in entry.AssetRemaps)
            {
                if (asset.OldPathId == 0 || asset.NewPathId == 0)
                    throw new InvalidDataException("A remap cannot point to a null asset.");
                if (dependency.Paths.TryGetValue(asset.OldPathId, out var previous) && previous != asset.NewPathId)
                    throw new InvalidDataException($"Conflicting PathIDs for {entry.OldCabId}/{asset.OldPathId}.");
                dependency.Paths[asset.OldPathId] = asset.NewPathId;
                dependency.Targets.Add(asset.NewPathId);
            }
        }

        Count = _byCab.Values.Sum(c => c.Paths.Count);
        if (Count == 0) throw new InvalidDataException("No matching assets found.");
    }

    internal Dependency? Lookup(string path) => _byCab.GetValueOrDefault(Path.GetFileName(path));

    internal sealed record Dependency(string OldCab, string NewCab)
    {
        public Dictionary<long, long> Paths { get; } = new();
        public HashSet<long> Targets { get; } = new();
        public bool Renamed => !OldCab.Equals(NewCab, StringComparison.OrdinalIgnoreCase);
    }
}
