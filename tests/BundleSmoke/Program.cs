using AssetsTools.NET;
using AssetsTools.NET.Extra;
using WTT_BundleMaster;
using WTT_BundleMaster.Services;

if (args is ["--export-optics", var game, var schema])
{
    OpticTests.ExportSchema(game, schema);
    return;
}

if (args.Length < 2) throw new ArgumentException("Provide SPT 4.1 and 5.0.x roots, then optional mod bundle directories.");
var source = BundleMapper.ResolveRoot(args[0]);
var target = BundleMapper.ResolveRoot(args[1]);
var work = Directory.CreateTempSubdirectory("BundleMaster-").FullName;
Console.WriteLine($"Test output: {work}");
var config = new ConfigurationService();
config.Config.LogLevel = LogLevel.Info;
var log = new LogService(new SynchronizationContext(), config);
var mapper = new RemapperService(new WpfFileDialogService(), log, config);
var replacer = new ReplacerService(log, config);
await mapper.LoadDefaultRemapAsync();
ShowLog();
var map = mapper.Map ?? throw new InvalidDataException("Missing embedded map.");

await OpticTests.VerifyAsync(source, work, replacer, map);
Check(log.Logs.Any(e => e.Message.Contains("4 updated") && e.Message.Contains("Verified 4 optic modes")),
    "The main conversion summary omitted migrated optics.");
Check(Inspect(Path.Combine(work, "converted", "defaultmaterial")).Shader ==
      Inspect(Path.Combine(target, "defaultmaterial")).Shader, "Mixed run did not update the material.");
ShowLog();

var brokenScope = OpticTests.CreateBrokenScope(source, work);
var scopeDir = Path.GetDirectoryName(brokenScope)!;
var originalScope = File.ReadAllBytes(brokenScope);
config.Config.Overwrite = true;
config.Config.CompressBundles = false;
await replacer.ProcessBundlesAsync(scopeDir, scopeDir, map);
config.Config.Overwrite = false;
config.Config.CompressBundles = true;
Check(replacer.Progress is { Failed: 1, Updated: 0 } &&
      log.Logs.Any(e => e.Level == LogLevel.Error && e.Message.Contains("ScopeTransform")),
    "Missing ScopeTransform was not reported.");
Check(originalScope.SequenceEqual(File.ReadAllBytes(brokenScope)) && Directory.GetFiles(scopeDir).Length == 1,
    "Failed optic validation changed the source or left a staged file.");
log.Clear();

var input = Directory.CreateDirectory(Path.Combine(work, "input")).FullName;
var output = Path.Combine(work, "output");
var snapshots = new List<BundleProgress>();
replacer.ProgressChanged += snapshots.Add;
Check(BatchWorkers.Resolve(0) is >= 1 && BatchWorkers.Resolve(0) <= Environment.ProcessorCount,
    "Automatic worker limit out of range.");
Check(BatchWorkers.Resolve(int.MaxValue) == Environment.ProcessorCount, "Worker limit exceeded processor count.");
try
{
    await replacer.ProcessBundlesAsync(input, output, map);
    throw new Exception("Empty input was accepted.");
}
catch (InvalidOperationException ex) when (ex.Message.Contains("No UnityFS"))
{
    Check(!replacer.IsProcessing && snapshots.Last().Stage == BundleStage.Stopped, "Stopped job stayed active.");
}
const string material = "defaultmaterial";
File.Copy(Path.Combine(source, material), Path.Combine(input, material));
var before = Inspect(Path.Combine(input, material));
var expected = Inspect(Path.Combine(target, material));
Check(before.Shader != expected.Shader, "Expected different shader IDs.");
foreach (var compress in new[] { true, false })
{
    config.Config.CompressBundles = compress;
    await replacer.ProcessBundlesAsync(input, output, map);
    ShowLog();
    var after = Inspect(Path.Combine(output, material));
    Check(after.Shader == expected.Shader && after.Cab == expected.Cab, "Shader did not resolve to the target.");
    Check(after.LocalId == before.LocalId, "Local ID changed.");
    Check(after.Preload == expected.Shader, "Preload did not follow the shader.");
    var bytes = File.ReadAllBytes(Path.Combine(output, material));
    config.Config.Overwrite = true;
    await replacer.ProcessBundlesAsync(output, output, map);
    ShowLog();
    Check(bytes.SequenceEqual(File.ReadAllBytes(Path.Combine(output, material))), "Second run changed the bundle.");
    config.Config.Overwrite = false;
}

var invalid = Path.Combine(input, "broken.bundle");
File.WriteAllBytes(invalid, "UnityFS\0"u8.ToArray());
await replacer.ProcessBundlesAsync(input, output, map);
Check(replacer.Progress is { Stage: BundleStage.Complete, Total: 2, Completed: 2, Failed: 1, Updated: 1 },
    "Failed bundle was omitted or counted twice.");
Check(log.Logs.Any(e => e.Level == LogLevel.Error && e.Message.Contains("broken.bundle")), "Missing file error.");
log.Clear();
File.Delete(invalid);

var other = "CAB-00000000000000000000000000000001";
var renamed = "CAB-00000000000000000000000000000002";
var custom = new RemapIndex([
    new() { OldCabId = other, NewCabId = other, AssetRemaps = [new() { OldPathId = before.Shader, NewPathId = 42 }] },
    new() { OldCabId = before.Cab, NewCabId = renamed, AssetRemaps = [
        new() { OldPathId = before.Shader, NewPathId = 99 },
        new() { OldPathId = before.LocalId, NewPathId = 100 }
    ] }
]);
await replacer.ProcessBundlesAsync(input, output, custom);
ShowLog();
var changed = Inspect(Path.Combine(output, material));
Check(changed.Cab == renamed && changed.Shader == 99 && changed.Preload == 99 && changed.LocalId == before.LocalId,
    "CAB-scoped remap failed.");

// The custom output references CAB "renamed" at PathID 99. Model a pack
// that supplies that CAB in another directory, then break only the PathID.
var pack = Directory.CreateDirectory(Path.Combine(work, "pack")).FullName;
var checkedPack = Path.Combine(work, "checked");
var consumer = Path.Combine(pack, "consumer.bundle");
var provider = Path.Combine(Directory.CreateDirectory(Path.Combine(pack, "shared")).FullName, "provider.bundle");
File.Copy(Path.Combine(output, material), consumer);
await replacer.ProcessBundlesAsync(pack, checkedPack, custom);
Check(!log.Logs.Any(e => e.Level == LogLevel.Warning), "Already redirected CAB was reported missing.");
ShowLog();
await replacer.ProcessBundlesAsync(pack, checkedPack, map);
Check(log.Logs.Any(e => e.Level == LogLevel.Warning && e.Message.Contains(renamed)), "Unknown CAB was ignored.");
ShowLog();

WriteProvider(99);
var staging = consumer + "." + Guid.NewGuid().ToString("N") + ".tmp";
File.Copy(consumer, staging);
File.Copy(consumer, staging + ".packed");
snapshots.Clear();
config.Config.WorkerCount = 1;
await replacer.ProcessBundlesAsync(pack, checkedPack, map);
config.Config.WorkerCount = 0;
Check(snapshots.Select(p => p.Stage).Distinct().SequenceEqual(new[] { BundleStage.Scanning,
    BundleStage.Indexing, BundleStage.Processing, BundleStage.Checking, BundleStage.Complete }),
    "Missing progress stage.");
Check(snapshots.All(p => p.Active <= p.Workers && p.Workers <= 1 && p.Percent is >= 0 and <= 100),
    "Invalid worker count or percentage.");
Check(snapshots.Last() is { Total: 2, Completed: 2, Updated: 1, Failed: 0, Percent: 100, Active: 0 },
    "Incorrect final counts or staging file processed.");
Check(!log.Logs.Any(e => e.Level == LogLevel.Warning), "Valid sibling dependency was reported missing.");
Check(File.ReadAllBytes(consumer).SequenceEqual(File.ReadAllBytes(Path.Combine(checkedPack, "consumer.bundle"))),
    "Local-only references changed.");
Check(Inspect(Path.Combine(checkedPack, "shared", "provider.bundle")).Shader == expected.Shader,
    "Game shader in the provider was not updated.");
ShowLog();

WriteProvider(100);
File.Copy(consumer, Path.Combine(pack, "another.bundle"));
await replacer.ProcessBundlesAsync(pack, checkedPack, map);
Check(log.Logs.Count(e => e.Level == LogLevel.Warning && e.Message.Contains($"{renamed}/99") &&
    e.Message.Contains("2 affected")) == 1, "Missing local PathID not grouped by dependency.");
ShowLog();

void WriteProvider(long id)
{
    var manager = new AssetsManager();
    try
    {
        var bundle = manager.LoadBundleFile(Path.Combine(input, material));
        var file = manager.LoadAssetsFileFromBundle(bundle, 0);
        file.file.GetAssetsOfType(AssetClassID.Material).Single().PathId = id;
        var entry = bundle.file.BlockAndDirInfo.DirectoryInfos[0];
        entry.Name = renamed;
        entry.SetNewData(file.file);
        using var writer = new AssetsFileWriter(File.Create(provider));
        bundle.file.Write(writer);
    }
    finally
    {
        manager.UnloadAll();
    }
}

foreach (var (folder, i) in args.Skip(2).Select((path, i) => (path, i)))
{
    config.Config.CompressBundles = true;
    await replacer.ProcessBundlesAsync(folder, Path.Combine(work, $"mods-{i}"), map);
    ShowLog();
}

config.Config.LastRemapSdkPath = args[0];
config.Config.LastRemapGamePath = args[1];
config.Config.LastRemapOutputPath = Path.Combine(work, "map.json");
await mapper.GenerateRemapAsync();
ShowLog();
await mapper.LoadRemapAsync(config.Config.LastRemapOutputPath);
ShowLog();
Check(mapper.Map?.Count == map.Count, "Generated map count differs from built-in map for builds 40743 and 48982.");
config.Config.CompressBundles = false;
await replacer.ProcessBundlesAsync(Path.Combine(work, "optics"), Path.Combine(work, "regenerated"), mapper.Map!);
Check(log.Logs.Any(e => e.Message.Contains("4 updated") && e.Message.Contains("Verified 4 optic modes")),
    "Regenerated remap did not migrate the mixed bundle folder.");
ShowLog();
Console.WriteLine("PASS");

void ShowLog()
{
    foreach (var entry in log.Logs.Where(e => !e.Message.StartsWith("No target bundle"))) Console.WriteLine(entry.Message);
    Check(!log.Logs.Any(e => e.Level == LogLevel.Error), "Service logged an error.");
    log.Clear();
}

static void Check(bool success, string message)
{
    if (!success) throw new InvalidDataException(message);
}

static (long LocalId, string Cab, long Shader, long Preload) Inspect(string path)
{
    var manager = new AssetsManager();
    try
    {
        var bundle = manager.LoadBundleFile(path);
        var file = manager.LoadAssetsFileFromBundle(bundle, 0);
        var material = file.file.GetAssetsOfType(AssetClassID.Material).Single();
        var pointer = manager.GetBaseField(file, material)["m_Shader"];
        var fileId = pointer["m_FileID"].AsInt;
        var cab = Path.GetFileName(file.file.Metadata.Externals[fileId - 1].PathName);
        var manifest = manager.GetBaseField(file, file.file.GetAssetsOfType(AssetClassID.AssetBundle).Single());
        var preload = manifest["m_PreloadTable"]["Array"].Children.Single(p => p["m_FileID"].AsInt == fileId);
        return (material.PathId, cab, pointer["m_PathID"].AsLong, preload["m_PathID"].AsLong);
    }
    finally
    {
        manager.UnloadAll();
    }
}
