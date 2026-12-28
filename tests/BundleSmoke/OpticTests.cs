using System.IO.Compression;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using WTT_BundleMaster;

internal static class OpticTests
{
    private const string Scope = "assets/content/items/mods/scopes/scope_30mm_burris_fullfield_tac30_1_4x24.bundle";

    // Only export component layouts, script identities and unbound defaults. No prefab or art assets.
    public static void ExportSchema(string target, string output)
    {
        var manager = new AssetsManager();
        try
        {
            var bundle = manager.LoadBundleFile(Path.Combine(BundleMapper.ResolveRoot(target), Scope));
            var instance = manager.LoadAssetsFileFromBundle(bundle, 0);
            var file = instance.file;
            var components = file.GetAssetsOfType(AssetClassID.MonoBehaviour)
                .Select(info => (info, root: manager.GetBaseField(instance, info))).ToList();

            using var buffer = new MemoryStream();
            using var writer = new AssetsFileWriter(buffer) { BigEndian = false };
            foreach (var name in new[] { "OpticSettings", "OpticSight" })
            {
                var script = file.GetAssetsOfType(AssetClassID.MonoScript)
                    .Select(info => (info.PathId, root: manager.GetBaseField(instance, info)))
                    .Single(s => s.root["m_ClassName"].AsString == name);
                var (info, root) = components.Single(x => x.root["m_Script"]["m_PathID"].AsLong == script.PathId);
                var type = file.Metadata.TypeTreeTypes[info.TypeIdOrIndex];
                type.ScriptTypeIndex = 0;
                type.Write(writer, 22, true);
                ClearPointers(root);
                foreach (var field in new[] { script.root, root })
                {
                    var bytes = field.WriteToByteArray(false);
                    writer.Write(bytes.Length);
                    writer.Write(bytes);
                }
            }
            using var zip = new GZipStream(File.Create(output), CompressionLevel.SmallestSize);
            zip.Write(buffer.ToArray());
        }
        finally { manager.UnloadAll(); }
    }

    public static async Task VerifyAsync(string source, string work, ReplacerService replacer, RemapIndex map)
    {
        var input = Directory.CreateDirectory(Path.Combine(work, "optics")).FullName;
        var output = Path.Combine(work, "converted");
        var repeat = Path.Combine(work, "repeat");
        const string elcan = "scope_all_elcan_specter_dr_1-4.bundle";
        const string nightforce = "scope_34mm_nightforce_atacr_7_35x56.bundle";
        string[] names = [Path.GetFileName(Scope), elcan, nightforce];
        foreach (var name in names)
            File.Copy(Path.Combine(source, Path.GetDirectoryName(Scope)!, name), Path.Combine(input, name));

        // Use the normal converter on a mixed mod folder in one pass.
        File.Copy(Path.Combine(source, "defaultmaterial"), Path.Combine(input, "defaultmaterial"));
        await replacer.ProcessBundlesAsync(input, output, map);
        if (replacer.Progress is not { Total: 4, Updated: 4, Failed: 0 })
            throw new InvalidDataException("Mixed bundle migration failed.");
        await replacer.ProcessBundlesAsync(output, repeat, map);
        if (replacer.Progress is not { Updated: 0, Failed: 0 }) throw new InvalidDataException("Repeated optic migration.");

        foreach (var name in names)
        {
            var path = Path.Combine(output, name);
            if (!File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(Path.Combine(repeat, name))))
                throw new InvalidDataException("Converted scope changed on repeat.");
            var manager = new AssetsManager();
            try
            {
                var bundle = manager.LoadBundleFile(path);
                var instance = manager.LoadAssetsFileFromBundle(bundle, 0);
                var file = instance.file;
                var scripts = file.GetAssetsOfType(AssetClassID.MonoScript).ToDictionary(
                    a => a.PathId, a => manager.GetBaseField(instance, a)["m_ClassName"].AsString);
                if (scripts.Values.Any(n => n is "ScopeData" or "ScopeReticle" or "ScopeEffectsData" or
                        "ScopeCameraData" or "ScopeSmoothCameraData"))
                    throw new InvalidDataException("Obsolete optic script remains.");
                var components = file.GetAssetsOfType(AssetClassID.MonoBehaviour)
                    .ToDictionary(a => a.PathId, a => manager.GetBaseField(instance, a));
                string Class(AssetTypeValueField root) => scripts[root["m_Script"]["m_PathID"].AsLong];
                var sights = components.Values.Where(c => Class(c) == "OpticSight").ToList();
                if (sights.Count != (name == elcan ? 2 : 1)) throw new InvalidDataException("Missing optic mode.");
                var fovs = new HashSet<float>();
                foreach (var sight in sights)
                {
                    var id = sight["_opticSettings"]["m_PathID"].AsLong;
                    var settings = components[id];
                    var owner = file.GetAssetInfo(settings["m_GameObject"]["m_PathID"].AsLong);
                    if (Class(settings) != "OpticSettings" ||
                        !manager.GetBaseField(instance, owner)["m_Component"]["Array"].Children
                            .Any(c => c["component"]["m_PathID"].AsLong == id))
                        throw new InvalidDataException("Settings detached from optic.");
                    var camera = settings["_camera"];
                    if (name == elcan) fovs.Add(camera["_discrete"]["_fieldOfView"].AsFloat);
                    else if (!camera["_isAdjustableOptic"].AsBool ||
                             Class(components[camera["_adjustable"]["_scopeZoomHandler"]["m_PathID"].AsLong]) != "ScopeZoomHandler")
                        throw new InvalidDataException("Missing adjustable zoom.");
                    if (name == nightforce && settings["_aimModule"]["_mesh"]["m_PathID"].AsLong == 0)
                        throw new InvalidDataException("Missing reticle mesh.");
                }
                if (name == elcan && !fovs.SetEquals([23f, 5.75f]))
                    throw new InvalidDataException("Fixed optic modes changed.");
            }
            finally { manager.UnloadAll(); }
        }
    }

    public static string CreateBrokenScope(string source, string work)
    {
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(work, "invalid-optic")).FullName, "broken.bundle");
        var manager = new AssetsManager();
        try
        {
            var bundle = manager.LoadBundleFile(Path.Combine(source, Scope));
            var instance = manager.LoadAssetsFileFromBundle(bundle, 0);
            var file = instance.file;
            var script = file.GetAssetsOfType(AssetClassID.MonoScript)
                .Single(x => manager.GetBaseField(instance, x)["m_ClassName"].AsString == "OpticSight");
            var sight = file.GetAssetsOfType(AssetClassID.MonoBehaviour)
                .Single(x => manager.GetBaseField(instance, x)["m_Script"]["m_PathID"].AsLong == script.PathId);
            var root = manager.GetBaseField(instance, sight);
            root["ScopeTransform"]["m_PathID"].AsLong = 0;
            sight.SetNewData(root);
            bundle.file.BlockAndDirInfo.DirectoryInfos[0].SetNewData(file);
            using var writer = new AssetsFileWriter(File.Create(path));
            bundle.file.Write(writer);
            return path;
        }
        finally { manager.UnloadAll(); }
    }

    private static void ClearPointers(AssetTypeValueField field)
    {
        if (field.TypeName.StartsWith("PPtr<", StringComparison.Ordinal))
        {
            field["m_FileID"].AsInt = 0;
            field["m_PathID"].AsLong = 0;
        }
        else foreach (var child in field.Children) ClearPointers(child);
    }
}
