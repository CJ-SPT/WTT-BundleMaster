using System.IO;
using AssetsTools.NET;
using AssetsTools.NET.Extra;

namespace WTT_BundleMaster;

public static class BundleMapper
{
    public static string ResolveRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            throw new DirectoryNotFoundException($"Bundle folder does not exist: {path}");

        var windows = Path.Combine(path, "EscapeFromTarkov_Data", "StreamingAssets", "Windows");
        if (Directory.Exists(windows)) return windows;
        if (File.Exists(Path.Combine(path, "EscapeFromTarkov.exe")))
            throw new DirectoryNotFoundException($"Missing game bundles in {windows}");
        return Path.GetFullPath(path);
    }

    public static bool IsBundle(string path)
    {
        // An interrupted in-place run can leave UnityFS staging files next to the originals.
        var suffix = path.EndsWith(".tmp.packed", StringComparison.OrdinalIgnoreCase) ? 11 :
            path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ? 4 : 0;
        if (suffix > 0 && path.Length > suffix + 32 && path[^(suffix + 33)] == '.' &&
            Guid.TryParseExact(path.AsSpan(path.Length - suffix - 32, 32), "N", out _))
            return false;

        using var stream = File.OpenRead(path);
        Span<byte> signature = stackalloc byte[8];
        return stream.ReadAtLeast(signature, signature.Length, false) == signature.Length &&
               signature.SequenceEqual("UnityFS\0"u8);
    }

    private record Asset(long Id, string Type, string Name, string? Container);
    private record Bundle(string Cab, List<Asset> Assets);

    public static IEnumerable<BundleRemapEntry> Match(string sourceRoot, string targetRoot, string relativePath)
    {
        var source = ReadBundle(Path.Combine(sourceRoot, relativePath));
        var target = ReadBundle(Path.Combine(targetRoot, relativePath));
        foreach (var old in source)
        {
            var current = target.SingleOrDefault(b => b.Cab.Equals(old.Cab, StringComparison.OrdinalIgnoreCase));
            if (source.Count == 1 && target.Count == 1) current = target[0];
            if (current == null) continue;
            var entry = MatchAssets(relativePath, old, current);
            if (entry.AssetRemaps.Count > 0) yield return entry;
        }
    }

    private static BundleRemapEntry MatchAssets(string relativePath, Bundle source, Bundle target)
    {
        var result = new BundleRemapEntry
        {
            OriginalBundlePath = relativePath,
            OldCabId = source.Cab,
            NewCabId = target.Cab
        };

        // An FBX may export many sub-assets. Never choose the first of several
        // same-named candidates, even if only one side has duplicate names.
        var oldGroups = source.Assets.GroupBy(a => (a.Type, a.Name));
        var newGroups = target.Assets.ToLookup(a => (a.Type, a.Name));
        foreach (var group in oldGroups)
        {
            var candidates = newGroups[group.Key];
            if (!candidates.Any()) continue;
            foreach (var old in group)
            {
                Asset? match = null;
                if (group.Count() == 1 && candidates.Count() == 1)
                    match = candidates.First();
                else if (old.Container != null && group.Count(a => a.Container == old.Container) == 1)
                {
                    var samePath = candidates.Where(a => a.Container == old.Container).Take(2).ToArray();
                    if (samePath.Length == 1) match = samePath[0];
                }

                if (match == null) continue;
                result.AssetRemaps.Add(new AssetRemap
                {
                    AssetName = old.Name, AssetType = old.Type,
                    OldPathId = old.Id, NewPathId = match.Id
                });
            }
        }
        return result;
    }

    public static IEnumerable<int> SerializedFiles(AssetBundleFile bundle)
    {
        // UnityFS directory flag 4 denotes serialized files. Raw .resS bytes
        // can happen to pass the library's header heuristic.
        var files = bundle.BlockAndDirInfo.DirectoryInfos;
        for (var i = 0; i < files.Count; i++)
            if ((files[i].Flags & 4) != 0) yield return i;
    }

    private static List<Bundle> ReadBundle(string path)
    {
        var manager = new AssetsManager();
        try
        {
            using var stream = File.OpenRead(path);
            var bundle = manager.LoadBundleFile(stream);
            return SerializedFiles(bundle.file)
                .Select(index => ReadAssets(manager, manager.LoadAssetsFileFromBundle(bundle, index)))
                .ToList();
        }
        finally
        {
            manager.UnloadAll();
        }
    }

    private static Bundle ReadAssets(AssetsManager manager, AssetsFileInstance instance)
    {
        var file = instance.file;
        if (!file.Metadata.TypeTreeEnabled)
            throw new InvalidDataException("Bundle has no embedded type tree.");

        var containers = new Dictionary<long, string>();
        foreach (var info in file.GetAssetsOfType(AssetClassID.AssetBundle))
        {
            var root = manager.GetBaseField(instance, info);
            foreach (var pair in root["m_Container"]["Array"].Children)
            {
                var pointer = pair["second"]["asset"];
                if (pointer["m_FileID"].AsInt == 0)
                    containers.TryAdd(pointer["m_PathID"].AsLong, pair["first"].AsString.ToLowerInvariant());
            }
        }

        var assets = new List<Asset>();
        foreach (var group in file.AssetInfos.GroupBy(i => i.TypeIdOrIndex))
        {
            var type = (AssetClassID)group.First().TypeId;
            if (type == AssetClassID.AssetBundle) continue;
            var template = manager.GetTemplateBaseField(instance, group.First());
            var nameField = template.Children.FindIndex(f => f.Name == "m_Name");
            if (nameField < 0) continue;
            foreach (var info in group)
            {
                if (info.PathId == 0) continue;
                string name;
                if (type == AssetClassID.Shader)
                {
                    var shader = manager.GetBaseField(instance, info);
                    name = shader["m_ParsedForm"]["m_Name"].AsString;
                }
                else if (type == AssetClassID.MonoScript)
                {
                    var script = manager.GetBaseField(instance, info);
                    name = $"{script["m_Namespace"].AsString}.{script["m_ClassName"].AsString}";
                }
                else if (nameField == 0)
                {
                    // Meshes, textures, audio, etc. start with a counted string.
                    // Skip their payloads, which can be hundreds of MB per bundle.
                    file.Reader.Position = info.GetAbsoluteByteOffset(file);
                    var length = file.Reader.ReadInt32();
                    if (length < 0 || length + 4L > info.ByteSize)
                        throw new InvalidDataException($"Invalid {type} name length.");
                    name = file.Reader.ReadStringLength(length);
                }
                else
                {
                    name = manager.GetBaseField(instance, info)["m_Name"].AsString;
                }
                if (!string.IsNullOrWhiteSpace(name))
                    assets.Add(new Asset(info.PathId, type.ToString(), name, containers.GetValueOrDefault(info.PathId)));
            }
        }
        return new Bundle(instance.name, assets);
    }
}
