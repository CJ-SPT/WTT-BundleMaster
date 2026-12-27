using System.IO;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using Field = AssetsTools.NET.AssetTypeValueField;

namespace WTT_BundleMaster.Services;

// Read the final bytes with a fresh manager. A successful in-memory conversion
// alone cannot detect broken script indices or detached prefab components.
internal sealed class OpticValidation(AssetsManager manager, AssetsFileInstance instance)
{
    public static void Verify(string path, Dictionary<string, List<long>> migrated)
    {
        var reader = new AssetsManager();
        try
        {
            using var stream = File.OpenRead(path);
            var bundle = reader.LoadBundleFile(stream);
            var checkedFiles = 0;
            foreach (var index in BundleMapper.SerializedFiles(bundle.file))
            {
                if (!migrated.TryGetValue(bundle.file.GetFileName(index), out var ids)) continue;
                var assets = reader.LoadAssetsFileFromBundle(bundle, index);
                if (OpticMigration.IsLegacy(assets.file))
                    throw new InvalidDataException("Legacy ScopeData remains in the converted file.");
                var validator = new OpticValidation(reader, assets);
                foreach (var id in ids) validator.VerifySight(id);
                checkedFiles++;
            }
            if (checkedFiles != migrated.Count)
                throw new InvalidDataException("A converted optic file is missing from the output.");
        }
        finally { reader.UnloadAll(); }
    }

    private void VerifySight(long id)
    {
        var sight = Behaviour(id, "OpticSight");
        Require(Local(sight["ScopeTransform"]), AssetClassID.Transform, "ScopeTransform");
        var lens = instance.file.GetAssetInfo(Local(sight["LensRenderer"]));
        if (lens == null || (AssetClassID)lens.TypeId is not (AssetClassID.MeshRenderer or AssetClassID.SkinnedMeshRenderer))
            throw new InvalidDataException($"Missing lens renderer on OpticSight {id}.");
        var settings = Behaviour(Local(sight["_opticSettings"]), "OpticSettings");
        var camera = settings["_camera"];
        if (camera["_isAdjustableOptic"].AsBool)
            Behaviour(Local(camera["_adjustable"]["_scopeZoomHandler"]), "ScopeZoomHandler");
    }

    private Field Behaviour(long id, string name)
    {
        var info = Require(id, AssetClassID.MonoBehaviour, name);
        var root = manager.GetBaseField(instance, info);
        var scriptId = Local(root["m_Script"]);
        var script = Require(scriptId, AssetClassID.MonoScript, name);
        var metadata = instance.file.Metadata;
        var index = info.GetScriptIndex(instance.file);
        if (index >= metadata.ScriptTypes.Count || metadata.ScriptTypes[index].FileId != 0 ||
            metadata.ScriptTypes[index].PathId != scriptId ||
            manager.GetBaseField(instance, script)["m_ClassName"].AsString != name)
            throw new InvalidDataException($"Invalid script binding for {name} {id}.");

        var owner = Require(Local(root["m_GameObject"]), AssetClassID.GameObject, name);
        var components = manager.GetBaseField(instance, owner)["m_Component"]["Array"].Children;
        if (!components.Any(c => Local(c["component"]) == id))
            throw new InvalidDataException($"{name} {id} is detached from its GameObject.");
        return root;
    }

    private AssetFileInfo Require(long id, AssetClassID type, string name)
    {
        var info = instance.file.GetAssetInfo(id);
        return id != 0 && info?.TypeId == (int)type
            ? info : throw new InvalidDataException($"Missing {name} reference ({type} {id}).");
    }

    private static long Local(Field p) => !p.IsDummy && p["m_FileID"].AsInt == 0 ? p["m_PathID"].AsLong : 0;
}
