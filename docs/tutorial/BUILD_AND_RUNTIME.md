# Build and runtime guide

[English README](../../README.md) · [한국어 README](../../README.ko.md) · [Release notes](../../RELEASE_NOTES.md)

Build and run the app, verify a package, or check its environment with the commands below. Run the build and launcher commands from the repository root. The publish script reads `VersionPrefix` from [Directory.Build.props](../../Directory.Build.props). [global.json](../../global.json) pins the SDK.

## Build Command

Open `OpenVisionLab.LabelingStudio.sln` in Visual Studio, select `OpenVisionLab.LabelingStudio` as the startup project, and build for x64. The other solution projects contain shared libraries.

```powershell
dotnet build .\OpenVisionLab.LabelingStudio.csproj -c Release -p:Platform=x64
```

## Running

Debug build and launch:

```powershell
dotnet build .\OpenVisionLab.LabelingStudio.sln -c Debug -p:Platform=x64
.\scripts\start-labeling-workbench.ps1 -AppMode Debug
```

Publish and run a local Release bundle:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\publish-win-x64.ps1 -Configuration Release
.\scripts\start-labeling-workbench.ps1 -AppMode Publish
```

A build from this source writes `OpenVisionLab Labeling Studio.exe` to `artifacts\publish\Release\win-x64\<VersionPrefix>`. The public 0.4.4 ZIP contains `OpenVisionLab.LabelingStudio.exe`. Extract that ZIP into a separate folder and verify its manifests before launching it. The release and publish manifests record source/build identity and the full payload's SHA-256 hashes.

## Package verification

Verify the local bundle produced by the publish command above.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\publish-win-x64.ps1 -Configuration Release -VerifyOnly
```

## Environment check CLI

From the output folder of the current source build, run the check in PowerShell.

```powershell
& '.\OpenVisionLab Labeling Studio.exe' --environment-self-test --json
```

For the public 0.4.4 ZIP, run `& '.\OpenVisionLab.LabelingStudio.exe' --environment-self-test --json` in the extracted folder.

The read-only check runs before WPF startup and emits one JSON document. For PowerShell automation, use `Start-Process -Wait` with redirected standard output. Exit codes are `0` (ready), `2` (needs attention), `64` (invalid arguments), and `70` (check failed).

## CI

[Windows CI](../../.github/workflows/ci.yml) checks the README, builds the Windows application, and checks whitespace. See the workflow for the checks and artifacts included in each run. GPU-dependent validation requires the selected runtime, weights, and data.

Sample information: `datasets/object-detection/coco128/coco128/README.txt`; [Python TCP protocol and mock-client examples](../../samples/python_protocol/README.md).


## Launcher configuration

The launcher reads `config/labeling-runtime.local.json` when present and otherwise uses [config/labeling-runtime.example.json](../../config/labeling-runtime.example.json). Set personal paths in the uncommitted local file.

The example's `labelingApp.publishExecutable` uses `${productVersion}`, resolved from `Directory.Build.props`. The default Publish commands therefore work without a local configuration file. The Debug example points to `artifacts/run/Debug/OpenVisionLab Labeling Studio.exe`. An explicit `-ConfigPath` wins over the local file, and the local file wins over the example. A custom `-ReleaseVersion` or bundle location requires an explicit configuration naming that exact bundle; the launcher never picks the greatest directory name or rewrites personal settings. Use `-AppMode Publish -CheckOnly` to print the resolved existing EXE without starting the app, Python, or model checks. Missing bundles fail with the expected path and publish command. The `-StartYolo` and `-StartPythonUi` switches start the YOLO runtime and Python UI, respectively. `-CheckYolo` runs the configured Python client with `--smoke-test` before launching the app; missing prerequisites or a failed check stop the launch.

## Writable storage and focused checks

Published bundles store recipe catalogs and default DATA under the existing
current-user application-data root, keeping the package payload unchanged.
`OPENVISIONLAB_LABELING_APP_DATA_ROOT` selects a separate profile; explicit
dataset output remains authoritative. Ordinary source builds without this
override retain their existing install-local recipe location. Existing catalogs
are not moved or imported automatically; use the explicit recipe import workflow.
Windows file-dialog history is shared by the account even when app profiles differ.

Run the small launcher path regression from the repository root:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Test-LabelingWorkbenchLauncher.ps1
```

It uses disposable path fixtures and does not launch executable fixtures. For an
actual package, verify the manifests again after normal GUI use and exit. Keep
JSON `status` and warning counts from the environment CLI with its exit code;
headless graphics warnings do not establish viewer or model readiness.

## Limitations

- There is no installer, code-signing package, or completed clean-PC install/upgrade/uninstall validation. A self-contained bundle includes .NET, but still needs compatible graphics and the selected model runtime. Basic or virtualized displays can be incompatible.
- Model runtimes and weights may require separate preparation and are not downloaded without approval. Support requires a registered adapter with compatible class/split/output mapping; an arbitrary GitHub model is not supported merely by its name.
- Local functional evidence does not establish production accuracy, long-run reliability, or takt time. A CI definition alone does not establish a successful hosted run. The manuals identify historical screen dates, not the appearance of the current build.
- Diagnostics use local user storage and explicit support-bundle export; there is no telemetry, cloud support, or automatic upload. The environment CLI cannot validate the Main Viewer's graphics context without opening that viewer and provides no training or inference commands.
- Recipe archive export includes the last saved recipe and full dataset with SHA-256 verification. Unsaved labels, unconfirmed candidates, and active jobs block export. Import uses a new location without overwriting existing data or automatically applying the recipe. Dataset versioning does not copy the full source dataset.
- Crash recovery covers one current image's unsaved boxes, segmentation, and review metadata. Restore/discard is explicit; candidates are excluded and labels still require saving. Drafts older than seven days or with mismatched recipe/dataset/image identity are not used.
- An interrupted explicit multi-file save recovers the last completed state on restart. Corrupt or inaccessible recovery records block workspace entry and produce logs. Process-termination checks do not prove resilience to power loss or storage failure.
- Anomaly AI decisions remain unconfirmed candidates. Only manual OK/NG review or explicitly approved folder-review results become training ground truth. Legacy review files cannot recover missing AI/user provenance.
- PatchCore is a bounded normal-only pilot. Synthetic or small-sample functional checks do not establish field quality; evaluate held-out production data separately from training and validation data.
- MobileSAM supports one starting box per object with multiple inclusion/exclusion points. Bounded tests covered exact metadata boxes, 20% expansion, 10% shrinkage, and 10% diagonal shifts; larger errors, arbitrary shapes, automatic multi-object separation, and field accuracy are unverified. Automatic confirmation/save and text/voice-based labeling are unsupported. The recipe restores the option when reopened. Restoring it does not run inference, confirm candidates, or save labels.
- Cloud accounts, team permissions, deployment pipelines, and camera/PLC control are outside the current product scope.
