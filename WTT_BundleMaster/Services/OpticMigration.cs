using System.IO;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using Field = AssetsTools.NET.AssetTypeValueField;

namespace WTT_BundleMaster.Services;

// EFT 48982 folds the old ScopeData, camera, effects and reticle behaviours into
// OpticSettings. Reuse ScopeData's object and script IDs so prefab links stay local.
internal sealed class OpticMigration(AssetsFile file)
{
    private static readonly byte[] ScopeDataId = Convert.FromHexString("2d879fe5767175ad1bbe99b0cee96286");

    public static bool IsLegacy(AssetsFile file) => file.Metadata.TypeTreeEnabled &&
        file.Metadata.TypeTreeTypes.Any(t => t.TypeId == (int)AssetClassID.MonoBehaviour &&
            t.ScriptIdHash.data.AsSpan().SequenceEqual(ScopeDataId));

    private readonly Dictionary<long, Field> _roots = [];
    private readonly Dictionary<string, List<long>> _components = [];
    private readonly HashSet<long> _removed = [];
    private readonly HashSet<long> _edited = [];

    // Remap the surviving fields after merging components. Otherwise the reference
    // check would include abandoned preloads and miss links in the new layouts.
    public void Capture(long id, Field root) => _roots.Add(id, root);

    private static long Id(Field pointer) => pointer["m_FileID"].AsInt == 0 ? pointer["m_PathID"].AsLong : 0;
    private static long Owner(Field component) => Id(component["m_GameObject"]);
    private static long Script(Field component) => Id(component["m_Script"]);
    private List<long> Components(string name) => _components.GetValueOrDefault(name) ?? [];

    public List<long> Apply(Func<Field, bool> remap)
    {
        if (file.Header.Version != 22 || file.Reader.BigEndian)
            throw new InvalidDataException("Unsupported serialized file format for legacy optics.");

        foreach (var info in file.GetAssetsOfType(AssetClassID.MonoBehaviour))
        {
            if (!_roots.TryGetValue(Script(_roots[info.PathId]), out var script)) continue;
            var name = script["m_ClassName"].AsString;
            if (!_components.TryGetValue(name, out var ids)) _components[name] = ids = [];
            ids.Add(info.PathId);
        }

        var sights = Components("OpticSight");
        var settings = Components("ScopeData");
        if (sights.Count == 0 || settings.Count == 0 || Components("OpticSettings").Count != 0 ||
            !sights.Select(id => Id(_roots[id]["ScopeData"])).ToHashSet().SetEquals(settings))
            throw new InvalidDataException("Legacy optic has missing, mixed or external scope settings.");

        var (settingsType, sightType) = OpticSchema.Load();
        foreach (var id in settings) ConvertSettings(id, settingsType.Defaults.Clone());
        foreach (var id in sights)
        {
            var source = _roots[id];
            var target = sightType.Defaults.Clone();
            CopyHeader(source, target);
            foreach (var key in new[] { "LensRenderer", "ScopeTransform", "DistanceToCamera", "IsThermalSightAvailableAt45Degrees" })
                Copy(source[key], target[key]);
            Copy(source["ScopeData"], target["_opticSettings"]);
            _roots[id] = target;
            _edited.Add(id);
        }

        ReplaceType(settings, settingsType);
        ReplaceType(sights, sightType);
        RemoveLegacyComponents(remap);
        return sights;
    }

    private void ConvertSettings(long id, Field target)
    {
        var source = _roots[id];
        if (source["NightVisionData"]["m_PathID"].AsLong != 0 || source["ThermalVisionData"]["m_PathID"].AsLong != 0)
            throw new InvalidDataException("Night and thermal optics require a separate vision conversion.");

        CopyHeader(source, target);
        var reticle = TakeLinked(source["Reticle"], "ScopeReticle");
        if (reticle != null)
            foreach (var key in new[] { "Mesh", "Position", "Rotation", "Scale" })
                Copy(reticle[key], target["_aimModule"][TargetName(key)]);

        var effects = TakeLinked(source["PostEffectsData"], "ScopeEffectsData");
        if (effects != null) CopyEffects(effects, target["_postEffects"]);

        // Fixed sights can have multiple modes, each with a camera on its own
        // optic_camera GameObject. Smooth zoom is normally on the prefab root.
        var cameras = Components("ScopeCameraData").Concat(Components("ScopeSmoothCameraData")).ToArray();
        var candidates = cameras.Where(c => Owner(_roots[c]) == Owner(source)).ToArray();
        if (candidates.Length == 0 && cameras.Length == 1) candidates = cameras;
        if (candidates.Length != 1) throw new InvalidDataException("Cannot identify the camera for an optic mode.");
        var cameraId = candidates[0];
        _removed.Add(cameraId);
        var camera = _roots[cameraId];
        var output = target["_camera"];
        foreach (var key in new[] { "NearClipPlane", "FarClipPlane", "OpticCullingMask", "OpticCullingMaskScale",
                     "CameraLodBiasController", "LodBiasFactor" })
            Copy(camera[key], output[TargetName(key)]);

        var smooth = Components("ScopeSmoothCameraData").Contains(cameraId);
        output["_isAdjustableOptic"].AsBool = smooth;
        var adjustable = output["_adjustable"];
        if (smooth)
        {
            foreach (var key in new[] { "MinMaxFieldOfView", "FieldOfViewCurve", "ReticleBlendCurve", "ZoomSensitivity",
                         "AdjustableOpticSensitivity" })
                Copy(camera[key], adjustable[TargetName(key)]);
            Copy(camera["AdjustableOpticSensitivity"], adjustable["_adjustableOpticSensitivityMax"]);
            var handlers = Components("ScopeZoomHandler");
            if (handlers.Count != 1) throw new InvalidDataException("Cannot identify the optic zoom handler.");
            adjustable["_scopeZoomHandler"]["m_PathID"].AsLong = handlers.Single();
        }
        else Copy(camera["FieldOfView"], output["_discrete"]["_fieldOfView"]);

        _roots[id] = target;
        _edited.Add(id);
    }

    private Field? TakeLinked(Field pointer, string name)
    {
        if (pointer["m_PathID"].AsLong == 0) return null;
        var id = Id(pointer);
        if (!Components(name).Contains(id)) throw new InvalidDataException($"Missing local {name}.");
        _removed.Add(id);
        return _roots[id];
    }

    private static void CopyEffects(Field source, Field target)
    {
        var chromatic = target["_chromaticAberrationSettings"];
        Copy(source["ChromaticAberration"], chromatic["_isEnabled"]);
        Copy(source["ChromaticAberrationAniso"], chromatic["_aniso"]);
        Copy(source["ChromaticAberrationShift"], chromatic["_shift"]);
        var bloom = target["_fastBloomSettings"];
        Copy(source["BloomOptimized"], bloom["_isEnabled"]);
        foreach (var key in new[] { "Intensity", "Threshold", "BlurSize" })
            Copy(source["BloomOptimized" + key], bloom[TargetName(key)]);
        foreach (var key in new[] { "FastVignette", "UltimateBloom", "Fisheye", "Tonemapping" })
            Copy(source[key], target[TargetName(key) + "Settings"]["_isEnabled"]);
        foreach (var key in new[] { "White", "AdaptionSpeed", "ExposureAdjustment", "MiddleGrey", "AdaptiveTextureSize", "Type" })
            Copy(source[key], target["_tonemappingSettings"][TargetName(key)]);
    }

    private static string TargetName(string key) => "_" + char.ToLowerInvariant(key[0]) + key[1..];

    private static void CopyHeader(Field source, Field target)
    {
        foreach (var key in new[] { "m_GameObject", "m_Enabled", "m_Script", "m_Name" })
            Copy(source[key], target[key]);
    }

    private static void Copy(Field source, Field target)
    {
        if (source.IsDummy || target.IsDummy || source.TemplateField.ValueType != target.TemplateField.ValueType)
            throw new InvalidDataException("Incompatible field in legacy optic.");
        target.Value = source.Value;
        target.Children = source.Children;
    }

    private void ReplaceType(List<long> ids, OpticSchema schema)
    {
        var typeIndex = ids.Select(id => file.GetAssetInfo(id).TypeIdOrIndex).Distinct().Single();
        var scriptId = ids.Select(id => Script(_roots[id])).Distinct().Single();
        var types = file.Metadata.TypeTreeTypes;
        schema.Type.ScriptTypeIndex = types[typeIndex].ScriptTypeIndex;
        if (file.Metadata.ScriptTypes[schema.Type.ScriptTypeIndex].PathId != scriptId)
            throw new InvalidDataException("Unexpected optic script index.");
        types[typeIndex] = schema.Type;
        file.GetAssetInfo(scriptId).SetNewData(schema.Script);
    }

    private void RemoveLegacyComponents(Func<Field, bool> remap)
    {
        var metadata = file.Metadata;
        var removedTypes = new HashSet<int>();
        foreach (var id in _removed.ToArray())
        {
            var component = _roots[id];
            _removed.Add(Script(component));
            removedTypes.Add(file.GetAssetInfo(id).TypeIdOrIndex);
            var owner = Owner(component);
            var list = _roots[owner]["m_Component"]["Array"].Children;
            if (list.RemoveAll(c => Id(c["component"]) == id) != 1)
                throw new InvalidDataException("Invalid legacy optic component list.");
            _edited.Add(owner);
        }

        var unusedShaders = RemoveReticleMaterials();
        bool Drop(Field p) => _removed.Contains(Id(p)) || unusedShaders.Contains(AssetPPtr.FromField(p));
        foreach (var info in file.GetAssetsOfType(AssetClassID.AssetBundle))
        {
            var bundle = _roots[info.PathId];
            var preloads = bundle["m_PreloadTable"]["Array"].Children;
            // Map both ends of each preload range, including overlapping ranges.
            var offsets = new int[preloads.Count + 1];
            for (var i = 0; i < preloads.Count; i++)
                offsets[i + 1] = offsets[i] + (Drop(preloads[i]) ? 0 : 1);
            foreach (var entry in bundle["m_Container"]["Array"].Children.Select(pair => pair["second"])
                         .Append(bundle["m_MainAsset"]))
            {
                var start = entry["preloadIndex"].AsInt;
                var length = entry["preloadSize"].AsInt;
                if (length == 0 && start < 0) continue;
                entry["preloadIndex"].AsInt = offsets[start];
                entry["preloadSize"].AsInt = offsets[start + length] - offsets[start];
            }
            preloads.RemoveAll(Drop);
            _edited.Add(info.PathId);
        }

        foreach (var (id, root) in _roots)
        {
            if (_removed.Contains(id)) continue;
            if (ContainsPointer(root, Drop))
                throw new InvalidDataException($"Object {id} still uses a legacy optic component.");
            if (remap(root) || _edited.Contains(id)) file.GetAssetInfo(id).SetNewData(root);
        }

        // Compact both Unity indices. The remaining path IDs never change.
        foreach (var id in _removed) metadata.RemoveAssetInfo(file.GetAssetInfo(id));
        foreach (var index in removedTypes.OrderDescending())
        {
            if (file.AssetInfos.Any(a => a.TypeIdOrIndex == index))
                throw new InvalidDataException("A legacy optic type is shared with an unconverted object.");
            metadata.TypeTreeTypes.RemoveAt(index);
            foreach (var asset in file.AssetInfos.Where(a => a.TypeIdOrIndex > index)) asset.TypeIdOrIndex--;
        }
        for (var index = metadata.ScriptTypes.Count - 1; index >= 0; index--)
        {
            var script = metadata.ScriptTypes[index];
            if (script.FileId != 0 || !_removed.Contains(script.PathId)) continue;
            metadata.ScriptTypes.RemoveAt(index);
            foreach (var type in metadata.TypeTreeTypes)
            {
                if (type.ScriptTypeIndex == index) throw new InvalidDataException("Removed script is still required.");
                if (type.ScriptTypeIndex != ushort.MaxValue && type.ScriptTypeIndex > index) type.ScriptTypeIndex--;
            }
        }
    }

    // The new aim module uses the mesh directly. Only retire a private reticle
    // material when it uses the removed 4.1 Crossfair shader and has no other owner.
    private HashSet<AssetPPtr> RemoveReticleMaterials()
    {
        var shaders = new HashSet<AssetPPtr>();
        foreach (var reticle in Components("ScopeReticle").Where(_removed.Contains))
        {
            var material = Id(_roots[reticle]["Material"]);
            if (!_roots.TryGetValue(material, out var root) || root["m_Shader"].IsDummy) continue;
            var shader = AssetPPtr.FromField(root["m_Shader"]);
            if (shader.FileId <= 0 || shader.PathId != -6742968995391281670L ||
                !file.Metadata.Externals[shader.FileId - 1].PathName.EndsWith(
                    "CAB-50ab6b506fde0aee3302e1752cb1a993", StringComparison.OrdinalIgnoreCase)) continue;
            if (HasOwner(p => Id(p) == material)) continue;
            _removed.Add(material);
            if (!HasOwner(p => AssetPPtr.FromField(p).Equals(shader))) shaders.Add(shader);
        }
        return shaders;
    }

    private bool HasOwner(Func<Field, bool> matches) =>
        _roots.Any(entry => !_removed.Contains(entry.Key) && ContainsPointer(entry.Value, matches, skipPreloads: true));

    private static bool ContainsPointer(Field field, Func<Field, bool> matches, bool skipPreloads = false)
    {
        if (skipPreloads && field.FieldName == "m_PreloadTable") return false;
        if (field.TypeName.StartsWith("PPtr<", StringComparison.Ordinal)) return matches(field);
        foreach (var child in field.Children)
            if (ContainsPointer(child, matches, skipPreloads)) return true;
        return false;
    }
}
