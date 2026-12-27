using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using WTT_BundleMaster.Services;

namespace WTT_BundleMaster;

public sealed class RemapperService(IFileDialogService dialogs, LogService logger, ConfigurationService config)
{
    public string GamePath => config.Config.LastRemapGamePath;
    public string SdkPath => config.Config.LastRemapSdkPath;
    public string OutputPath => config.Config.LastRemapOutputPath;
    public bool IsProcessing { get; private set; }
    public double Progress { get; private set; }
    public string CurrentFile { get; private set; } = "";
    public string LoadedName { get; private set; } = "";
    public RemapIndex? Map { get; private set; }
    public bool IsRemapLoaded => Map != null;
    public event Action? OnStateChanged;

    public async Task PickSdkPath()
    {
        var path = await dialogs.PickDirectoryAsync("Select SPT 4.1 or its StreamingAssets\\Windows folder");
        if (!string.IsNullOrEmpty(path))
            await config.UpdateConfigAsync(c => c.LastRemapSdkPath = path);
    }

    public async Task PickGamePath()
    {
        var path = await dialogs.PickDirectoryAsync("Select SPT 5.0.x or its StreamingAssets\\Windows folder");
        if (!string.IsNullOrEmpty(path))
            await config.UpdateConfigAsync(c => c.LastRemapGamePath = c.GamePath = path);
        OnStateChanged?.Invoke();
    }

    public async Task PickOutputPath()
    {
        var path = await dialogs.PickSaveFileAsync("JSON Files|*.json", "Save Remap File");
        if (!string.IsNullOrEmpty(path))
            await config.UpdateConfigAsync(c => c.LastRemapOutputPath = path);
    }

    public const string DefaultName = "SPT 4.1 → 5.0.x (40743 → 48982)";
    public Task LoadDefaultRemapAsync() => LoadAsync(DefaultName, () =>
    {
        var stream = typeof(RemapperService).Assembly.GetManifestResourceStream(
            "WTT_BundleMaster.Resources.SPT-4.1-5.0.json.gz")
            ?? throw new FileNotFoundException("Built-in remap is missing.");
        return new GZipStream(stream, CompressionMode.Decompress);
    });

    public Task LoadRemapAsync(string path) => LoadAsync(Path.GetFileName(path), () => File.OpenRead(path));

    private Task LoadAsync(string name, Func<Stream> open) => RunAsync(name, () =>
    {
        using var stream = open();
        var entries = JsonSerializer.Deserialize<List<BundleRemapEntry>>(stream,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                      ?? throw new InvalidDataException("Empty remap.");
        return new RemapIndex(entries);
    });

    private async Task RunAsync(string name, Func<RemapIndex> build)
    {
        if (IsProcessing) return;
        IsProcessing = true;
        Progress = 0;
        CurrentFile = name;
        Map = null;
        OnStateChanged?.Invoke();
        try
        {
            Map = await Task.Run(build);
            LoadedName = name;
            logger.Log($"Loaded {name} with {Map.Count:N0} assets.", LogLevel.Success);
        }
        catch (Exception ex)
        {
            logger.Log($"Could not prepare remap. {ex.Message}", LogLevel.Error);
        }
        finally
        {
            IsProcessing = false;
            OnStateChanged?.Invoke();
        }
    }

    public Task GenerateRemapAsync()
    {
        var source = SdkPath;
        var target = GamePath;
        var output = OutputPath;
        return RunAsync(Path.GetFileName(output), () => Generate(source, target, output));
    }

    private RemapIndex Generate(string source, string target, string output)
    {
        source = BundleMapper.ResolveRoot(source);
        target = BundleMapper.ResolveRoot(target);
        if (Path.TrimEndingDirectorySeparator(source).Equals(Path.TrimEndingDirectorySeparator(target),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose different source and target installations.");
        if (!output.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose a .json file for the remap.");

        var files = Directory.GetFiles(source, "*", SearchOption.AllDirectories);
        var results = new ConcurrentBag<BundleRemapEntry>();
        var progressLock = new object();
        int processed = 0, missing = 0, unmatched = 0, failed = 0;
        var workers = BatchWorkers.Resolve(config.Config.WorkerCount);
        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = workers }, path =>
        {
            var relative = Path.GetRelativePath(source, path);
            try
            {
                if (!BundleMapper.IsBundle(path)) return;
                if (!File.Exists(Path.Combine(target, relative)))
                {
                    Interlocked.Increment(ref missing);
                    logger.Log($"No target bundle for {relative}", LogLevel.Info);
                    return;
                }

                var entries = BundleMapper.Match(source, target, relative).ToList();
                if (entries.Count == 0) Interlocked.Increment(ref unmatched);
                foreach (var entry in entries) results.Add(entry);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref failed);
                logger.Log($"Cannot compare {relative}. {ex.Message}", LogLevel.Error);
            }
            finally
            {
                lock (progressLock)
                {
                    processed++;
                    if (processed % 100 == 0 || processed == files.Length)
                    {
                        Progress = processed * 100.0 / files.Length;
                        CurrentFile = relative;
                        OnStateChanged?.Invoke();
                    }
                }
            }
        });

        logger.Log($"{results.Count:N0} CABs matched. {missing} missing bundles, {unmatched} without matches, {failed} errors.",
            failed > 0 ? LogLevel.Error : LogLevel.Success);
        var entries = results.OrderBy(e => e.OriginalBundlePath, StringComparer.Ordinal)
            .ThenBy(e => e.OldCabId, StringComparer.Ordinal).ToList();
        var index = new RemapIndex(entries);
        var staged = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Create(staged))
                JsonSerializer.Serialize(stream, entries, new JsonSerializerOptions { WriteIndented = true });
            File.Move(staged, output, true);
        }
        finally
        {
            File.Delete(staged);
        }
        return index;
    }
}
