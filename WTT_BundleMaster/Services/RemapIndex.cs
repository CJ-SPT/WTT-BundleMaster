using System.IO;

namespace WTT_BundleMaster;

public sealed class RemapIndex
{
    private readonly Dictionary<string, Dependency> _byCab = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dependency> _renamedTargets = new(StringComparer.OrdinalIgnoreCase);
    // Recognize the 40743 → 48982 OpticSight script pair in both built-in and regenerated maps.
    internal bool SupportsOptics => Lookup("CAB-4c8de154fea0e1b5c327a448a8108807")?.Paths
        .GetValueOrDefault(8689935317926321199L) == 7587713863844486591L;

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
                _byCab.Add(entry.OldCabId, dependency = new Dependency(entry.OldCabId, entry.NewCabId, entry.OriginalBundlePath));
            if (!dependency.NewCab.Equals(entry.NewCabId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Conflicting target CABs for {entry.OldCabId}.");

            if (dependency.Renamed && !_renamedTargets.ContainsKey(entry.NewCabId))
                _renamedTargets.Add(entry.NewCabId, new Dependency(entry.NewCabId, entry.NewCabId, entry.OriginalBundlePath));

            foreach (var asset in entry.AssetRemaps)
            {
                if (asset.OldPathId == 0 || asset.NewPathId == 0)
                    throw new InvalidDataException("A remap cannot point to a null asset.");
                if (dependency.Paths.TryGetValue(asset.OldPathId, out var previous) && previous != asset.NewPathId)
                    throw new InvalidDataException($"Conflicting PathIDs for {entry.OldCabId}/{asset.OldPathId}.");
                dependency.Paths[asset.OldPathId] = asset.NewPathId;
                dependency.Targets.Add(asset.NewPathId);
                if (dependency.Renamed) _renamedTargets[entry.NewCabId].Targets.Add(asset.NewPathId);
            }
        }

        Count = _byCab.Values.Sum(c => c.Paths.Count);
        if (Count == 0) throw new InvalidDataException("No matching assets found.");
    }

    internal Dependency? Lookup(string cab) =>
        _byCab.GetValueOrDefault(cab) ?? _renamedTargets.GetValueOrDefault(cab);

    internal sealed record Dependency(string OldCab, string NewCab, string BundlePath)
    {
        public Dictionary<long, long> Paths { get; } = new();
        public HashSet<long> Targets { get; } = new();
        public bool Renamed => !OldCab.Equals(NewCab, StringComparison.OrdinalIgnoreCase);
    }
}
