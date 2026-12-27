using System.Collections.Concurrent;
using System.IO;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using WTT_BundleMaster.Services;

namespace WTT_BundleMaster;

public sealed class ReplacerService(LogService logger, ConfigurationService config)
{
    public bool IsProcessing { get; private set; }
    public event Action? StateChanged;
    public event Action<BundleProgress>? ProgressChanged;
    public BundleProgress? Progress { get; private set; }

    public async Task ProcessBundlesAsync(string inputDir, string outputDir, RemapIndex map)
    {
        if (IsProcessing) return;
        IsProcessing = true;
        var workers = BatchWorkers.Resolve(config.Config.WorkerCount);
        var tracker = new BundleTracker(workers, snapshot =>
        {
            Progress = snapshot;
            ProgressChanged?.Invoke(snapshot);
        });
        try
        {
            tracker.SetStage(BundleStage.Scanning);
            StateChanged?.Invoke();
            var compress = config.Config.CompressBundles;
            var overwrite = config.Config.Overwrite;
            // Keep the elapsed time and active file fresh during a long decompression or pack.
            await using (var timer = new Timer(_ => tracker.Tick(), null, 500, 500))
            {
                await Task.Run(() => Process(inputDir, outputDir, map, workers, compress, overwrite, tracker));
            }
            tracker.SetStage(BundleStage.Complete);
        }
        catch
        {
            tracker.SetStage(BundleStage.Stopped);
            throw;
        }
        finally
        {
            IsProcessing = false;
            StateChanged?.Invoke();
        }
    }

    private void Process(string inputDir, string outputDir, RemapIndex map, int workers,
        bool compress, bool overwrite, BundleTracker tracker)
    {
        var input = Path.TrimEndingDirectorySeparator(Path.GetFullPath(inputDir));
        var output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputDir));
        var inPlace = input.Equals(output, StringComparison.OrdinalIgnoreCase);
        if (inPlace && !overwrite)
            throw new InvalidOperationException("Select a separate output folder or explicitly enable overwrite.");
        if (!inPlace && (output.StartsWith(input + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                         input.StartsWith(output + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Use separate, non-overlapping input and output folders.");

        var files = Directory.GetFiles(input, "*", SearchOption.AllDirectories);
        var options = new ParallelOptions { MaxDegreeOfParallelism = workers, TaskScheduler = TaskScheduler.Default };
        tracker.SetStage(BundleStage.Indexing, files.Length);
        var (paths, localCabs) = IndexLocalCabs(files, input, options, tracker);
        if (paths.Length == 0) throw new InvalidOperationException("No UnityFS bundles found.");

        tracker.SetStage(BundleStage.Processing, paths.Length);
        logger.Log($"Processing {paths.Length:N0} bundles with up to {Math.Min(workers, paths.Length)} workers.", LogLevel.Info);
        var completed = new ConcurrentBag<Result>();
        int failed = 0;
        // Start expensive bundles early and avoid stranding work in per-thread chunks.
        var queue = Partitioner.Create(paths, EnumerablePartitionerOptions.NoBuffering);
        Parallel.ForEach(queue, options, path =>
        {
            var relative = Path.GetRelativePath(input, path);
            tracker.Start(relative);
            var result = new Result(relative);
            var success = false;
            try
            {
                ProcessSingleBundle(path, Path.Combine(output, relative), map, localCabs, compress, result);
                completed.Add(result);
                success = true;
                var detail = result.Optics > 0 ? $" Verified {result.Optics} migrated optic modes." : "";
                logger.Log($"{relative} updated {result.Pointers} references.{detail}", LogLevel.Info);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref failed);
                logger.Log($"Failed to process {relative}. {ex.Message}", LogLevel.Error);
            }
            finally
            {
                tracker.Finish(relative, updated: success && result.Changed, failed: !success);
            }
        });

        tracker.SetStage(BundleStage.Checking);
        var changed = completed.Count(r => r.Changed);
        var optics = completed.Sum(r => r.Optics);
        var unresolved = ReportDependencies(completed);
        if (optics > 0)
            logger.Log($"Migrated and verified {optics} optic modes in {completed.Count(r => r.Optics > 0)} bundles. " +
                       $"Saved to {output}", LogLevel.Success);
        logger.Log($"{changed} updated, {completed.Count - changed} unchanged, {failed} failed. " +
                   $"{unresolved} bundles with unresolved references. Elapsed {tracker.Elapsed.TotalSeconds:N1} s.",
            failed > 0 ? LogLevel.Error : unresolved > 0 ? LogLevel.Warning : LogLevel.Success);
    }

    private (string[] Paths, HashSet<string> Cabs) IndexLocalCabs(
        string[] files, string input, ParallelOptions options, BundleTracker tracker)
    {
        // Read only the UnityFS directories before any worker can replace an input.
        var names = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var paths = new ConcurrentBag<(string Path, long Size)>();
        Parallel.ForEach(files, options, path =>
        {
            var relative = Path.GetRelativePath(input, path);
            tracker.Start(relative);
            AssetsManager? manager = null;
            try
            {
                if (!BundleMapper.IsBundle(path)) return;
                // Own the stream even if parsing fails before AssetsManager registers it.
                using var stream = File.OpenRead(path);
                paths.Add((path, stream.Length));
                manager = new AssetsManager();
                var bundle = manager.LoadBundleFile(stream, unpackIfPacked: false);
                foreach (var index in BundleMapper.SerializedFiles(bundle.file))
                    names.TryAdd(bundle.file.GetFileName(index), 0);
            }
            catch (Exception ex) when (manager != null)
            {
                // Corrupt bundles are reported and counted once by the processing pass.
                logger.Log($"Could not index {relative}. {ex.Message}", LogLevel.Debug);
            }
            finally
            {
                manager?.UnloadAll();
                tracker.Finish(relative);
            }
        });
        var ordered = paths.OrderByDescending(p => p.Size).Select(p => p.Path).ToArray();
        return (ordered, names.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    private int ReportDependencies(IEnumerable<Result> completed)
    {
        // Wait for all workers so a failed output cannot satisfy another bundle's references.
        var published = completed.SelectMany(r => r.Objects)
            .ToLookup(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        var issues = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var unresolved = 0;
        foreach (var result in completed.OrderBy(r => r.File, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var (cab, paths) in result.LocalReferences)
            {
                var providers = published[cab];
                if (!providers.Any())
                    result.Missing.Add($"Local bundle failed to process ({cab})");
                else if (providers.Count() > 1)
                    result.Missing.Add($"Multiple bundles provide {cab}");
                else
                {
                    var objects = providers.First();
                    foreach (var id in paths)
                        if (!objects.Contains(id)) result.Missing.Add($"Missing local asset {cab}/{id}");
                }
            }

            if (result.Missing.Count == 0) continue;
            unresolved++;
            foreach (var issue in result.Missing)
            {
                if (!issues.TryGetValue(issue, out var files)) issues.Add(issue, files = []);
                files.Add(result.File);
            }
        }

        foreach (var (issue, files) in issues)
        {
            var extra = files.Count > 3 ? $" and {files.Count - 3} more" : "";
            logger.Log($"{issue} — {files.Count} affected: {string.Join(", ", files.Take(3))}{extra}.", LogLevel.Warning);
            foreach (var file in files.Skip(3)) logger.Log($"{file}: {issue}", LogLevel.Info);
        }
        return unresolved;
    }

    private sealed class Result(string file)
    {
        public string File { get; } = file;
        public int Pointers;
        public Dictionary<string, List<long>> MigratedSights { get; } = [];
        public int Optics => MigratedSights.Values.Sum(ids => ids.Count);
        public bool Changed;
        public Dictionary<string, HashSet<long>> Objects { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, HashSet<long>> LocalReferences { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Missing { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static void ProcessSingleBundle(string input, string output, RemapIndex map,
        HashSet<string> localCabs, bool compress, Result result)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var temp = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var packed = temp + ".packed";
        try
        {
            var manager = new AssetsManager();
            try
            {
                using var stream = File.OpenRead(input);
                var bundle = manager.LoadBundleFile(stream);
                var indices = BundleMapper.SerializedFiles(bundle.file).ToArray();
                if (indices.Length == 0) throw new InvalidDataException("Missing serialized files.");
                foreach (var index in indices)
                {
                    var instance = manager.LoadAssetsFileFromBundle(bundle, index);
                    var changed = Rewrite(manager, instance, map, localCabs, result);
                    result.Objects.Add(instance.name, instance.file.AssetInfos.Select(a => a.PathId).ToHashSet());
                    if (!changed) continue;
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
                if (input.Equals(output, StringComparison.OrdinalIgnoreCase)) return;
                File.Copy(input, temp);
            }
            var staged = temp;
            if (result.Changed && compress)
            {
                Compress(temp, packed);
                staged = packed;
            }
            if (result.MigratedSights.Count > 0)
                OpticValidation.Verify(staged, result.MigratedSights);
            File.Move(staged, output, true);
        }
        finally
        {
            File.Delete(temp);
            File.Delete(packed);
        }
    }

    private static bool Rewrite(AssetsManager manager, AssetsFileInstance instance, RemapIndex map,
        HashSet<string> localCabs, Result result)
    {
        var file = instance.file;
        var externals = file.Metadata.Externals;
        // PPtr file IDs are 1-based indices into THIS serialized file's externals.
        // File ID 0 and the asset table itself belong to the mod.
        var dependencies = new Dictionary<int, RemapIndex.Dependency>();
        var local = new Dictionary<int, HashSet<long>>();
        var renamed = false;
        for (var i = 0; i < externals.Count; i++)
        {
            var ext = externals[i];
            var name = Path.GetFileName(ext.PathName);
            // Sibling bundles retain their own object IDs, including when overriding a game CAB.
            if (localCabs.Contains(name))
            {
                if (!result.LocalReferences.TryGetValue(name, out var ids))
                    result.LocalReferences.Add(name, ids = []);
                local.Add(i + 1, ids);
                continue;
            }

            var dependency = map.Lookup(name);
            if (dependency == null)
            {
                if (name.StartsWith("CAB-", StringComparison.OrdinalIgnoreCase))
                    result.Missing.Add($"CAB absent from input and remap ({name})");
                continue;
            }

            dependencies.Add(i + 1, dependency);
            if (!dependency.Renamed) continue;
            ext.PathName = ext.PathName.Replace(dependency.OldCab, dependency.NewCab, StringComparison.OrdinalIgnoreCase);
            renamed = true;
        }

        var optics = map.SupportsOptics && OpticMigration.IsLegacy(file) ? new OpticMigration(file) : null;
        if (optics == null && dependencies.Count == 0 && (local.Count == 0 || !file.Metadata.TypeTreeEnabled)) return false;
        if (!file.Metadata.TypeTreeEnabled)
            throw new InvalidDataException("The bundle has no type tree to locate external references.");

        var modified = renamed;
        foreach (var group in file.AssetInfos.GroupBy(a => a.TypeIdOrIndex))
        {
            var template = manager.GetTemplateBaseField(instance, group.First());
            if (!HasReferences(template, renamed) && (optics == null || group.First().TypeId != (int)AssetClassID.MonoScript))
                continue;
            foreach (var asset in group)
            {
                var root = manager.GetBaseField(instance, asset);
                if (optics != null)
                {
                    optics.Capture(asset.PathId, root);
                    continue;
                }
                if (!RewriteField(root, dependencies, local, renamed, result)) continue;
                var data = root.WriteToByteArray(file.Reader.BigEndian);
                if (!renamed && data.Length != asset.ByteSize)
                    throw new InvalidDataException($"Unexpected size change for object {asset.PathId}.");
                asset.SetNewData(data);
                modified = true;
            }
        }
        if (optics != null)
        {
            result.MigratedSights.Add(instance.name,
                optics.Apply(root => RewriteField(root, dependencies, local, renamed, result)));
            modified = true;
        }
        return modified;
    }

    private static bool HasReferences(AssetTypeTemplateField field, bool renamed) =>
        field.Name == "m_FileID" || (renamed && field.ValueType == AssetValueType.String) ||
        field.Children.Any(child => HasReferences(child, renamed));

    private static bool RewriteField(AssetTypeValueField field,
        Dictionary<int, RemapIndex.Dependency> dependencies, Dictionary<int, HashSet<long>> local, bool renamed, Result result)
    {
        if (field.Children.Count == 2 && field.Children[0].FieldName == "m_FileID" &&
            field.Children[1].FieldName == "m_PathID")
        {
            var fileId = field.Children[0].AsInt;
            var path = field.Children[1];
            if (fileId <= 0 || path.AsLong == 0) return false;
            if (local.TryGetValue(fileId, out var ids))
            {
                ids.Add(path.AsLong);
                return false;
            }
            if (!dependencies.TryGetValue(fileId, out var dependency)) return false;
            if (!dependency.Paths.TryGetValue(path.AsLong, out var replacement))
            {
                if (!dependency.Targets.Contains(path.AsLong))
                {
                    if (dependency.Renamed)
                        throw new InvalidDataException($"Cannot redirect {dependency.OldCab} with unmapped asset {path.AsLong}.");
                    var source = string.IsNullOrEmpty(dependency.BundlePath) ? dependency.OldCab : dependency.BundlePath;
                    result.Missing.Add($"Unmapped game asset {source} (PathID {path.AsLong})");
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
            changed |= RewriteField(child, dependencies, local, renamed, result);
        return changed;
    }

    private static void Compress(string input, string output)
    {
        var manager = new AssetsManager();
        try
        {
            using var stream = File.OpenRead(input);
            var bundle = manager.LoadBundleFile(stream);
            using var writer = new AssetsFileWriter(File.Create(output));
            bundle.file.Pack(writer, AssetBundleCompressionType.LZMA);
        }
        finally
        {
            manager.UnloadAll();
        }
    }
}
