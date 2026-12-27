# WTT BundleMaster for SPT 4.1 → 5.0.x

BundleMaster updates external asset references in UnityFS mod bundles. The built-in map pairs EFT **40743** (Unity 2022.3.43f1) with **48982** (Unity 6000.5.7f1). It contains 161,421 asset matches across 5,828 serialized files in 5,827 game bundles.

## Port a mod

1. Open `WTT_BundleMaster.exe` and check the build numbers in the loaded map banner.
2. In **Converter**, click **Browse** beside **Source folder** to choose the mod bundle folder. Keep the original bundles as a backup.
3. Select a separate, preferably empty output folder outside the source tree. Existing files at matching output paths will be replaced.
4. Click **Process bundles** and check the activity log. Review unresolved CABs or PathIDs before installing the output. Use **Asset search** to look up a name or PathID and compare source and target IDs.
5. Place the processed bundles in a test copy of the mod, retaining its other files. Check prefabs, textures and materials in game.

The processor scans subfolders and keeps relative paths. It copies unchanged bundles byte for byte, skips non-bundle files, and uses LZMA for changed bundles unless compression is disabled in Settings. In-place overwrite is optional.

### What gets changed

A Unity object reference identifies a serialized file and a PathID within it. The tool uses the source file's external dependency table to select the correct CAB before changing a PathID. This includes material shader pointers and AssetBundle preload tables. Local object IDs, local references and the original Unity version are preserved.

The tool needs embedded type trees to edit references. It cannot recompile embedded shaders, migrate incompatible components or scripts, or reconstruct removed assets. An unchanged bundle may still require a Unity rebuild. Unresolved references can also point to other mods. Review them against your mod's dependencies.

## Make a map for a different build

Open **Remaps** in the sidebar. Select the source and target installations in that order, or select their respective `EscapeFromTarkov_Data\StreamingAssets\Windows` directories. Pick an output JSON filename and click **Generate and load remap**. Use **Load JSON** to reuse that map in another session. The bundled map stays available.

Generation compares files with the same relative path. It matches named assets by Unity class ID and name, using the container path to disambiguate duplicates when possible. It skips ambiguous matches. For the built-in pair, 742 source bundles had no same-path target and one empty scene had no matching named assets. Set logging to Info to inspect missing paths.

## Build and verify

Use Windows x64 with a .NET SDK that targets .NET 8, the .NET 8 Desktop Runtime and WebView2. From the repository root, run the following in PowerShell.

```powershell
dotnet build -c Release
dotnet publish WTT_BundleMaster/WTT_BundleMaster.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None -o bin/publish
dotnet run --project tests/BundleSmoke -c Release -- "E:\SPT 4.1.x" "E:\SPT 5.0.x"
```

The smoke test expects the two builds above. It checks shader and preload resolution, local identity, CAB collisions, compression, repeat processing, and generation and reloading of the JSON map. Append optional mod bundle directories to process copies. The test prints its temporary output directory.

The embedded resource is gzip-compressed BundleMaster JSON at `WTT_BundleMaster/Resources/SPT-4.1-5.0.json.gz`. The original 2019 → 2022 JSON remains in the repository for manual loading.
