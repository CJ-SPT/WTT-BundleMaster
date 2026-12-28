# WTT BundleMaster for SPT 4.1 → 5.0.x

BundleMaster updates external asset references in UnityFS mod bundles. The built-in map pairs EFT **40743** (Unity 2022.3.43f1) with **48982** (Unity 6000.5.7f1). It contains 161,421 asset matches across 5,828 serialized files in 5,827 game bundles.

The Windows x64 portable executable includes the .NET runtime, interface files, remap and optic layouts. It uses the Windows WebView2 Runtime. You can convert mod bundles without either game installation.

## Port a mod

1. Open `WTT_BundleMaster.exe` and check the build numbers in the loaded map banner.
2. In **Converter**, click **Browse** beside **Source folder** to choose the mod bundle folder. Keep the original bundles as a backup.
3. Select a separate, preferably empty output folder outside the source tree. Existing files at matching output paths will be replaced.
4. Click **Process bundles**. The same pass converts supported scopes and magnifiers alongside other assets. Check the activity log for updated files, verified optic modes and unresolved CABs or PathIDs. Use **Asset search** to look up a name or PathID and compare source and target IDs.
5. Place the processed bundles in a test copy of the mod, retaining its other files. Check prefabs, textures and materials in game.

The processor scans subfolders and keeps relative paths. It copies unchanged bundles byte for byte, skips non-bundle files, and uses LZMA for changed bundles unless compression is disabled in Settings. In-place overwrite is optional.

### Performance and progress

**Settings → Parallel workers** controls both conversion and remap generation. **Auto** chooses a limit at the start of each job based on logical processors and memory headroom. It reserves roughly 10% of processors and budgets 512 MiB per worker. Choose a number to override the limit, up to the logical processor count. Large bundles can use more memory than this estimate. Reduce the limit if memory runs low.

The bar above the activity log shows the current stage, elapsed time, an active file and busy workers. Indexing counts all files. Processing starts a separate count for UnityFS bundles and shows how many were updated, unchanged or failed. The Windows taskbar also shows conversion progress when the window is minimized. The percentage measures files completed, so a large bundle can take longer than several small ones. Each worker handles one bundle at a time. Switching off **LZMA compression** speeds up conversion at the cost of larger output files.

### Scopes and magnifiers

The built-in remap and JSON maps containing the same EFT 40743 → 48982 OpticSight script mapping convert legacy optics during normal processing. You can rerun a pack that already had its references remapped.

BundleMaster reopens each migrated bundle before replacing the destination file. It checks the script bindings, component attachments, scope transform, lens renderer, optic settings and adjustable zoom handler. If a check fails, the destination stays untouched. The activity log reports the number of verified modes and bundles and the output folder. When using a separate output folder, install the files from that folder before testing in game.

For supported fixed and adjustable scopes and magnifiers, BundleMaster merges legacy ScopeData, camera, effects and reticle fields into OpticSettings. It relinks OpticSight and the zoom handler, preserves per-mode fields of view, zoom curves and reticle meshes, and rebuilds the affected component lists and preload ranges. It drops the obsolete Crossfair material only when the retired reticle was its only owner in the file. Existing 5.0 optics skip this step.

Use a separate output folder and review failures. Ambiguous camera layouts and legacy thermal or night vision data require manual work. Check lens rendering, reticle alignment and each zoom mode in-game. The tool cannot create a missing decorative lens.

### Dependency warnings

Select the entire mod bundle folder, including shared bundles alongside the item subfolders. The processor checks references against the other bundles in that run. It preserves sibling assets and their IDs. Warnings are grouped by the missing dependency or asset. Set **Settings → Log level** to **Info** before processing to see additional affected paths.

- **CAB absent from input and remap** means the file is outside the selected folder and the current remap. Check the mod's required packs and the source game build.
- **Missing local asset** means the referenced bundle is present but lacks the requested PathID. Check for mixed versions of the mod.
- **Unmapped game asset** means a known game bundle has no match for that PathID in the loaded map. Check the source build or reassign the asset in Unity.

### What gets changed

A Unity object reference identifies a serialized file and a PathID within it. The tool uses the source file's external dependency table to select the correct CAB before changing a PathID. This includes material shader pointers and AssetBundle preload tables. Surviving objects retain their IDs and the file retains its original Unity version.

The tool needs embedded type trees to edit references. It cannot recompile embedded shaders, automatically update arbitrary scripts, or reconstruct removed assets. An unchanged bundle may still require a Unity rebuild. Unresolved references can also point to other mods. Review them against your mod's dependencies.

## Make a map for a different build

Open **Remaps** in the sidebar. Select the source and target installations in that order, or select their respective `EscapeFromTarkov_Data\StreamingAssets\Windows` directories. Pick an output JSON filename and click **Generate and load remap**. Use **Load JSON** to reuse that map in another session. The bundled map stays available.

Generation compares files with the same relative path. It matches named assets by Unity class ID and name, using the container path to disambiguate duplicates when possible. It skips ambiguous matches. For the built-in pair, 742 source bundles had no same-path target and one empty scene had no matching named assets. Set logging to Info to inspect missing paths.

## Build and verify

Use Windows x64 with a .NET SDK that targets .NET 10, the .NET 10 Desktop Runtime and WebView2. From the repository root, run the following in PowerShell. Distribute `bin/portable/WTT_BundleMaster.exe` on its own.

```powershell
dotnet build -c Release
dotnet publish WTT_BundleMaster/WTT_BundleMaster.csproj -c Release -p:PublishProfile=Portable
dotnet run --project tests/BundleSmoke -c Release -- "E:\SPT 4.1.x" "E:\SPT 5.0.x"
```

The smoke test expects the two builds above. It checks fixed and adjustable optics, shader and preload resolution, local identity, CAB collisions, compression, progress reporting, worker limits, repeat processing, and generation and reloading of the JSON map. Append optional mod bundle directories to process copies. The test prints its temporary output directory.

To regenerate the embedded optic type layouts and unbound defaults from build 48982, run `dotnet run --project tests/BundleSmoke -c Release -- --export-optics "E:\SPT 5.0.x" WTT_BundleMaster/Resources/Optics-48982.gz` and rebuild.

The embedded remap is gzip-compressed BundleMaster JSON at `WTT_BundleMaster/Resources/SPT-4.1-5.0.json.gz`. The original 2019 → 2022 JSON remains in the repository for manual loading.
