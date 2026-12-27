using System.IO;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using WTT_BundleMaster.Services;

namespace WTT_BundleMaster;

public sealed class ReplacerService(LogService logger, ConfigurationService config)
{
    public bool IsProcessing { get; private set; }
    public event Action? StateChanged;

    public async Task ProcessBundlesAsync(string inputDir, string outputDir, RemapIndex map)
    {
        if (IsProcessing) return;
        IsProcessing = true;
        try
        {
            StateChanged?.Invoke();
            await ProcessAsync(inputDir, outputDir, map);
        }
        finally
        {
            IsProcessing = false;
            StateChanged?.Invoke();
        }
    }

    private async Task ProcessAsync(string inputDir, string outputDir, RemapIndex map)
    {
        var input = Path.TrimEndingDirectorySeparator(Path.GetFullPath(inputDir));
        var output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputDir));
        var inPlace = input.Equals(output, StringComparison.OrdinalIgnoreCase);
        if (inPlace && !config.Config.Overwrite)
            throw new InvalidOperationException("Select a separate output folder or explicitly enable overwrite.");
        if (!inPlace && (output.StartsWith(input + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                         input.StartsWith(output + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Use separate, non-overlapping input and output folders.");

        var compress = config.Config.CompressBundles;
        var paths = await Task.Run(() => Directory.EnumerateFiles(input, "*", SearchOption.AllDirectories)
            .Where(BundleMapper.IsBundle).ToArray());
        if (paths.Length == 0) throw new InvalidOperationException("No UnityFS bundles found.");

        int changed = 0, unchanged = 0, failed = 0, unresolved = 0;
        await Parallel.ForEachAsync(paths, new ParallelOptions { MaxDegreeOfParallelism = 2 }, (path, _) =>
        {
            var relative = Path.GetRelativePath(input, path);
            try
            {
                var result = ProcessSingleBundle(path, Path.Combine(output, relative), map, compress);
                if (result.Changed) Interlocked.Increment(ref changed);
                else Interlocked.Increment(ref unchanged);
                if (result.Missing.Count > 0)
                {
                    Interlocked.Increment(ref unresolved);
                    logger.Log($"{relative} has {result.Missing.Count} unmapped dependencies or assets. " +
                        string.Join(", ", result.Missing.Take(4)), LogLevel.Warning);
                }
                logger.Log($"{relative} updated {result.Pointers} references.", LogLevel.Info);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref failed);
                logger.Log($"Failed to process {relative}. {ex.Message}", LogLevel.Error);
            }
            return ValueTask.CompletedTask;
        });
        logger.Log($"{changed} updated, {unchanged} unchanged, {failed} failed. " +
                   $"{unresolved} bundles with unresolved references.",
            failed > 0 ? LogLevel.Error : unresolved > 0 ? LogLevel.Warning : LogLevel.Success);
    }

    private sealed class Result
    {
        public int Pointers;
        public bool Changed;
        public HashSet<string> Missing { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static Result ProcessSingleBundle(string input, string output, RemapIndex map, bool compress)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var temp = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var packed = temp + ".packed";
        var result = new Result();
        try
        {
            var manager = new AssetsManager();
            try
            {
                var bundle = manager.LoadBundleFile(input);
                var indices = BundleMapper.SerializedFiles(bundle.file).ToArray();
                if (indices.Length == 0) throw new InvalidDataException("Missing serialized files.");
                foreach (var index in indices)
                {
                    var instance = manager.LoadAssetsFileFromBundle(bundle, index);
                    if (!Rewrite(manager, instance, map, result)) continue;
                    bundle.file.BlockAndDirInfo.DirectoryInfos[index].SetNewData(instance.file);
                    result.Changed = true;
                }
                if (result.Changed)
                {
                    using var writer = new AssetsFileWriter(File.Create(temp));
                    bundle.file.Write(writer);
                }
            }
            finally
            {
                manager.UnloadAll();
            }

            if (!result.Changed)
            {
                if (input.Equals(output, StringComparison.OrdinalIgnoreCase)) return result;
                File.Copy(input, temp);
            }
            if (result.Changed && compress)
            {
                Compress(temp, packed);
                File.Move(packed, output, true);
            }
            else
            {
                File.Move(temp, output, true);
            }
            return result;
        }
        finally
        {
            File.Delete(temp);
            File.Delete(packed);
        }
    }

    private static bool Rewrite(AssetsManager manager, AssetsFileInstance instance, RemapIndex map, Result result)
    {
        var file = instance.file;
        var externals = file.Metadata.Externals;
        // PPtr file IDs are 1-based indices into THIS serialized file's externals.
        // File ID 0 and the asset table itself belong to the mod.
        var dependencies = new Dictionary<int, RemapIndex.Dependency>();
        var renamed = false;
        for (var i = 0; i < externals.Count; i++)
        {
            var ext = externals[i];
            var dependency = map.Lookup(ext.PathName);
            if (dependency == null)
            {
                var name = Path.GetFileName(ext.PathName);
                if (name.StartsWith("CAB-", StringComparison.OrdinalIgnoreCase))
                    result.Missing.Add(name);
                continue;
            }

            dependencies.Add(i + 1, dependency);
            if (!dependency.Renamed) continue;
            ext.PathName = ext.PathName.Replace(dependency.OldCab, dependency.NewCab, StringComparison.OrdinalIgnoreCase);
            renamed = true;
        }

        if (dependencies.Count == 0) return false;
        if (!file.Metadata.TypeTreeEnabled)
            throw new InvalidDataException("The bundle has no type tree to locate external references.");

        var modified = renamed;
        foreach (var group in file.AssetInfos.GroupBy(a => a.TypeIdOrIndex))
        {
            var template = manager.GetTemplateBaseField(instance, group.First());
            if (!HasReferences(template, renamed)) continue;
            foreach (var asset in group)
            {
                var root = manager.GetBaseField(instance, asset);
                if (!RewriteField(root, dependencies, renamed, result)) continue;
                var data = root.WriteToByteArray(file.Reader.BigEndian);
                if (!renamed && data.Length != asset.ByteSize)
                    throw new InvalidDataException($"Unexpected size change for object {asset.PathId}.");
                asset.SetNewData(data);
                modified = true;
            }
        }
        return modified;
    }

    private static bool HasReferences(AssetTypeTemplateField field, bool renamed) =>
        field.Name == "m_FileID" || (renamed && field.ValueType == AssetValueType.String) ||
        field.Children.Any(child => HasReferences(child, renamed));

    private static bool RewriteField(AssetTypeValueField field,
        Dictionary<int, RemapIndex.Dependency> dependencies, bool renamed, Result result)
    {
        if (field.Children.Count == 2 && field.Children[0].FieldName == "m_FileID" &&
            field.Children[1].FieldName == "m_PathID")
        {
            var fileId = field.Children[0].AsInt;
            var path = field.Children[1];
            if (fileId <= 0 || !dependencies.TryGetValue(fileId, out var dependency) || path.AsLong == 0)
                return false;
            if (!dependency.Paths.TryGetValue(path.AsLong, out var replacement))
            {
                if (!dependency.Targets.Contains(path.AsLong))
                {
                    if (dependency.Renamed)
                        throw new InvalidDataException($"Cannot redirect {dependency.OldCab} with unmapped asset {path.AsLong}.");
                    result.Missing.Add($"{dependency.OldCab}/{path.AsLong}");
                }
                return false;
            }
            if (path.AsLong == replacement) return false;
            path.AsLong = replacement;
            result.Pointers++;
            return true;
        }

        if (renamed && field.TemplateField.ValueType == AssetValueType.String)
        {
            var text = field.AsString;
            if (!text.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase)) return false;
            foreach (var dependency in dependencies.Values)
            {
                if (!dependency.Renamed || !text.Contains(dependency.OldCab, StringComparison.OrdinalIgnoreCase)) continue;
                field.AsString = text.Replace(dependency.OldCab, dependency.NewCab, StringComparison.OrdinalIgnoreCase);
                return true;
            }
        }

        var changed = false;
        foreach (var child in field.Children)
            changed |= RewriteField(child, dependencies, renamed, result);
        return changed;
    }

    private static void Compress(string input, string output)
    {
        var manager = new AssetsManager();
        try
        {
            var bundle = manager.LoadBundleFile(input);
            using var writer = new AssetsFileWriter(File.Create(output));
            bundle.file.Pack(writer, AssetBundleCompressionType.LZMA);
        }
        finally
        {
            manager.UnloadAll();
        }
    }
}
