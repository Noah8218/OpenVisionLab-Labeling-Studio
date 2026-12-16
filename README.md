# OpenVisionLab Labeling Studio

Label industrial images, train models and compare their mistakes on one Windows PC. With Smart Mask, you can correct a rough outline with a few clicks and review the result before saving.

[![Version 0.5.0](https://img.shields.io/badge/version-0.5.0-blue)](Directory.Build.props)
![Windows 10/11 x64](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-blue)
![.NET 8](https://img.shields.io/badge/.NET-8-512BD4)
[![MIT License](https://img.shields.io/badge/license-MIT-green)](LICENSE)
[![Public CI](https://img.shields.io/github/actions/workflow/status/Noah8218/OpenVisionLab-Labeling-Studio/ci.yml?branch=main&label=public%20CI)](https://github.com/Noah8218/OpenVisionLab-Labeling-Studio/actions/workflows/ci.yml)

English | [한국어](README.ko.md)

![Smart Mask first selects both capsules. After correction, only the left capsule remains blue when the image reopens.](docs/tutorial/images/readme/en/hero-smart-mask.gif)

**Keep only the left capsule.** The first mask connects two capsules across a strip of background. Mark the left capsule to keep it and the right one to exclude it. Compare the two corrections, choose **With prior mask**, then confirm and save. The blue label is still there when you reopen the image.

[Watch the 11-second demo](docs/tutorial/images/readme/en/hero-smart-mask.mp4) · [Build and try it](#try-it-in-3-steps) · Captured in the app with a VisA photo. Idle time omitted.

## Supported tasks

| Object detection | Segmentation | Anomaly detection |
| --- | --- | --- |
| [![Box around a bent PCB pin](docs/tutorial/images/readme/en/detection-washer.png)](#object-detection) | [![Separating two capsules](docs/tutorial/images/readme/en/segmentation-bubble.png)](#segmentation-and-smart-mask) | [![Capsule photos and their review status](docs/tutorial/images/readme/en/anomaly-grid-disk.png)](#anomaly-detection) |
| **Ground truth:** axis-aligned boxes | **Ground truth:** polygons and pixel masks | **Ground truth:** reviewed image-level OK/NG decisions |
| **Models:** YOLOv5, YOLOv8, YOLO11 | **Models:** YOLOv8-seg, YOLO11-seg, U-Net | **Models:** YOLOv8/YOLO11 classification, PatchCore (pilot) |

**3D labeling.** With the 3D viewer components installed, you can edit C3D height-map masks and label points in supported ASCII PLY and PCD files. The original scan stays intact.

## Workflow

**Dataset → Labeling → Training → Model Comparison → Inference**

Set up image folders, classes and splits in a recipe. Label the images and train two models on the same data. Open a disagreement in Labeling, check the ground truth, then return to the comparison. If you save a correction, re-evaluate the models before choosing one for inspection.

## AI proposes candidates

AI results are candidates for review.<br>
The operator confirms the result and saves the labels as separate actions.<br>
Training leaves the inspection model unchanged until you choose a replacement.

## Task details

### Object detection

![Close-up of a bent pin boxed beside straight pins on a VisA PCB1 board](docs/tutorial/images/readme/en/detection-washer.png)

Compare the bent pin in VisA PCB1 `002.JPG` with the straight pins beside it. The single box is a reference label derived from the authors’ defect mask. Check that it encloses the full bend.

Draw a box around the object, check its class and bounds, then select **Save labels**.
Choose a two-point drag or click the top, bottom, left and right extremes to create an axis-aligned box.

- **Same position.** Use **Copy original position** to copy the saved labels from the previous image without moving them.
- **Small shift.** If the previous image has one saved box and the current image has no labels or pending edits, choose **Locate previous box**. Check the overlapping match, select **Apply match**, then save.
- **No target.** Mark the image as **No object**.

Use **1–9** to select a class and **Ctrl+Enter** to save and advance.

### Segmentation and Smart Mask

![Smart Mask with an inclusion point on the left capsule and an exclusion point on the right](docs/tutorial/images/readme/en/segmentation-bubble.png)

In `002.JPG` from VisA’s capsules set, the goal is to label one whole capsule. The green point keeps the left capsule and the red point excludes its neighbor. The operator created this mask in the app. VisA’s original masks mark defects.

1. **Start with a box.** In a segmentation recipe, turn on **Auto contour** in **Labeling options** and draw a starting box to get a MobileSAM candidate.
2. **Refine the boundary.** To refine the candidate, click to include a point or Alt+click to exclude one. Each point recalculates the mask. Choose **Full** to recalculate the whole mask with the next point, or **Local** to add or remove the connected region while keeping your manual edits.
3. **Compare corrections.** Use **Previous** and **Next** to revisit correction steps, and compare **Standard** with **With prior mask** when both are available. You can also paint or erase directly on the candidate to fix its boundary.
4. **Save the selected mask.** Choose **Confirm label** for the displayed mask to make it an editable label, then **Save labels** to write it to the ground-truth files. To dismiss an unwanted candidate before confirmation, choose **Skip** in Candidate Review. **Ctrl+Enter** saves and opens the next unfinished image.

Generating, correcting, or switching candidates leaves ground-truth files unchanged. You can also label manually with a polygon, brush or eraser.


### Anomaly detection

![Close-up of a leaking capsule in VisA photo 048.JPG, with image review status on the left](docs/tutorial/images/readme/en/anomaly-grid-disk.png)

The enlarged photo shows a leak in VisA capsule image `048.JPG`. The authors classified the whole image as anomalous. The queue on the left shows their labels for eight photos, four normal and four anomalous. Four more await review.

Select **Normal (OK)** or **Anomalous (NG)** to save the image decision and advance to the next unreviewed image.
Boxes and masks are optional. **G** switches the image queue to grid view.
YOLOv8/YOLO11 classification learns from both OK and NG examples; PatchCore learns from reviewed-normal images.
PatchCore returns an image decision, score/threshold, location candidates, and a heatmap. **View heatmap** opens read-only review without changing labels, candidates, or the model.

## Try it in 3 steps

1. Clone `https://github.com/Noah8218/OpenVisionLab-Labeling-Studio.git` and open the repository folder.
2. Build and launch the app with the two commands in [Build from source](#build-from-source).
3. Create an object-detection recipe with `datasets/object-detection/coco128/coco128/images/train2017` as the source image folder. Choose a separate empty output folder, set the classes, then open Labeling. See the [included sample notices](datasets/object-detection/coco128/coco128/README.txt).

Python and weights are model-specific requirements for training, inference, and MobileSAM assistance; manual labeling does not require them.

## Quick start

1. Create a recipe and select object detection, segmentation, or anomaly detection.
2. Select the source image folder and a separate recipe output folder. Check the class names and order.
3. Open Labeling, annotate or review images, and save the labels or OK/NG decisions.
4. Open Training, select the model runtime, run Dataset Health, and check the training settings before starting.
5. Compare trained results under the same evaluation conditions. Explicitly set the inspection model and save the settings.
6. In Inference, check the model and images, then run inference. In Candidate Review, use **Class** and **Confidence** to choose which candidates to show. Bulk confirmation applies only to eligible candidates currently shown. Save confirmed labels in Labeling.

See the [step-by-step manual](docs/tutorial/README.md), [visual guide](docs/tutorial/labeling-workbench-tutorial.html), or [single-file guide](docs/tutorial/labeling-workbench-tutorial-standalone.html) for the full workflow.

## Installation and requirements

- Windows 10/11 x64; .NET 8 and WPF; one local operator.
- For source builds: .NET SDK **8.0.421**, pinned by [global.json](global.json), and PowerShell for the scripts below.
- A graphics driver supporting the SharpGL viewer's required framebuffer functions.
- Model-specific local Python environments and weights for training, inference, and MobileSAM assistance.

Build from source using the commands below. Keep the repository's `dll`, local `OpenVisionLab` libraries, and `third_party` assets with their aligned OpenCvSharp managed/native runtime. See [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt). Store personal runtime paths in the uncommitted `config/labeling-runtime.local.json`.

## One recipe, multiple models

A recipe shares source images, canonical class order, ground truth, train/valid/test membership, and data/configuration/model provenance across adapters.
Recipe save or training start records a content-based `dsv2-...` dataset version and SHA-256 identities; identical content reuses the version, while changed labels or splits create a new version.
The Dataset view shows the recorded version, and trained-model history records the version used.
On the **Runtime** tab of **Training**, selecting a registered model switches its Python executable, runtime folder, and communication script together; select the runtime folder if initial discovery fails.

Compare models on the same dataset version, classes, split, and evaluation settings. The comparison flags differences in these conditions. For a disputed image, use **Check in labeling** to inspect its ground truth, then choose **Return to model comparison**. If you corrected and saved ground truth or the evaluation is out of date, choose **Re-evaluate model** before setting the inspection model.

![Filter for errors, inspect the original PCB image and its labels, then return to the same comparison](docs/tutorial/images/readme/en/multimodel-comparison.gif)

**Both models flagged this board. Did they find the same defects?** The error filter narrows 442 test images to 32 with a missed or extra detection. Open image `003.JPG` in Labeling, hide the boxes to see the burn, then return to the same comparison. [Watch the 10.8-second demo](docs/tutorial/images/readme/en/multimodel-comparison.mp4). The recording uses saved evaluation results and omits idle time.

## Results on real PCB images

In this test, YOLOv8n missed fewer defective images (3 versus 8). YOLO11n rejected fewer normal images (1 versus 4). The better choice depends on which error costs more on your line.

The workflow above was also run end to end on 1,105 real PCB photos (1358×1104) from VisA PCB4. Boxes made from the dataset's defect masks were imported as YOLO labels on the dataset's own split (test: 40 defective, 402 normal images). YOLOv8n and YOLO11n were trained in the app, compared on the test split, and converted to TensorRT engines with the edge runtime.

| Model | mAP50 (app comparison) | Missed defective images | Normal images rejected | TensorRT FP16 GPU time |
| --- | ---: | ---: | ---: | ---: |
| YOLOv8n | 0.747 | 3 / 40 | 4 / 402 | 0.76 ms |
| YOLO11n | 0.723 | 8 / 40 | 1 / 402 | 0.82 ms |

![Both models detect dirt on the connector. Only YOLOv8n detects the burn at the upper right.](docs/tutorial/images/readme/visa-pcb4-test-result.png)

Both models flagged VisA PCB4 test image `003.JPG` as defective. The two crops show the same region. YOLOv8n found both defects. YOLO11n found the dirt on the connector and missed the burn at the upper right. Solid boxes show detections and their confidence scores. The dashed box marks the missed defect.

The comparison used a confidence threshold of 0.25, a 960 px input and an RTX 4070 SUPER. Results from 40 defective images in one dataset do not establish production accuracy.

The capsule and PCB photos come from [VisA](https://github.com/amazon-science/spot-diff) (Yang Zou et al., ECCV 2022), licensed under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/). The examples use crops, annotations, boxes derived from the authors’ masks and model predictions.

## Build from source

Windows 10/11 x64, .NET SDK **8.0.421**, and PowerShell are required.

```powershell
dotnet build .\OpenVisionLab.LabelingStudio.sln -c Debug -p:Platform=x64
.\scripts\start-labeling-workbench.ps1 -AppMode Debug
```

See [Build and runtime guide](docs/tutorial/BUILD_AND_RUNTIME.md) for build, launch, package verification, environment checks, and CI details.

## For developers

<details>
<summary>Build, run, verify a package, check the environment, and run CI</summary>

### Build Command

Open `OpenVisionLab.LabelingStudio.sln` in Visual Studio, select `OpenVisionLab.LabelingStudio` as the startup project, and build for x64. The solution also includes the shared library projects.

```powershell
dotnet build .\OpenVisionLab.LabelingStudio.csproj -c Release -p:Platform=x64
```

### Running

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

The local bundle goes into `artifacts\publish\Release\win-x64\0.5.0` because the script reads the numeric `VersionPrefix`. For a portable ZIP, extract to a new folder, verify the manifests and run `OpenVisionLab Labeling Studio.exe`. The manifests identify the source and build and list SHA-256 hashes for all payload files.

The example launcher resolves the Publish folder from `VersionPrefix` in `Directory.Build.props`; no local configuration is needed for the default bundle. An explicit `-ConfigPath` takes precedence over `config/labeling-runtime.local.json`, which takes precedence over the example. See [launcher configuration](docs/tutorial/BUILD_AND_RUNTIME.md#launcher-configuration) for custom bundles.

### Package verification

Verify the existing package without changing it:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\publish-win-x64.ps1 -Configuration Release -ReleaseVersion 0.5.0 -VerifyOnly
```

### Environment check CLI
Run from the folder containing the executable.

```powershell
& '.\OpenVisionLab Labeling Studio.exe' --environment-self-test --json
```

The read-only check runs before WPF startup and emits one JSON document. For PowerShell automation, use `Start-Process -Wait` with redirected standard output. Exit codes are `0` (ready), `2` (needs attention), `64` (invalid arguments), and `70` (check failed).

### CI

[Windows CI](.github/workflows/ci.yml) checks the README, builds the Windows application, and checks whitespace. See the workflow for the checks and artifacts included in each run. GPU-dependent validation requires the selected runtime, weights, and data.

Sample information: `datasets/object-detection/coco128/coco128/README.txt`; [Python TCP protocol and mock-client examples](samples/python_protocol/README.md).

</details>

## Documentation

- [User guide](docs/tutorial/README.md), [Visual guide](docs/tutorial/labeling-workbench-tutorial.html), [Single-file guide](docs/tutorial/labeling-workbench-tutorial-standalone.html)
- [Build and runtime](docs/tutorial/BUILD_AND_RUNTIME.md), [Release notes](RELEASE_NOTES.md)

## Known Limitations

- There is no installer, code-signing package, or completed clean-PC install/upgrade/uninstall validation. Even a self-contained bundle needs compatible graphics; basic or virtualized displays can be incompatible.
- Model runtimes and weights may need separate preparation and are not downloaded without approval. Model support requires a registered adapter with compatible class/split/output mapping.
- Checks on a single PC do not show production accuracy, long-run reliability, or takt time. PatchCore is a pilot that learns from normal images only.
- AI output remains a candidate. Confirmation and label saving are separate; automatic confirmation/save and text/voice-based labeling are unsupported.
- Cloud accounts, team permissions, deployment pipelines, and camera/PLC control are outside the current product scope.

See [Runtime limitations](docs/tutorial/BUILD_AND_RUNTIME.md#limitations) for archive, recovery, diagnostics, anomaly-ground-truth, and MobileSAM constraints.

## Version

Current version **0.5.0** · [Version source](Directory.Build.props) · [Release notes](RELEASE_NOTES.md)

You can now correct a single region in Smart Mask. For box labels, preview where the previous box fits in the next image. After fixing a label, return to model comparison to re-evaluate the models. Marking one image complete or incomplete now updates only that row in a large queue.

- **0.4.5** — The README now shows how to label 20 capsules in one photo. Application behavior is unchanged.
- **0.4.4** — Label import now saves the split chosen for imported images, so reopening the recipe no longer re-splits them by percentage. Adds results on real PCB images (VisA PCB4) to this README.
- **0.4.3** — Trains several YOLOv8/YOLO11 models in one queue on the same data and evaluates them on the test split when the queue finishes. Model comparison shows the difference between A and B, AP by class, F1 and recall by confidence, and per-image agreement, and recommends a model among those evaluated on the same dataset version. The chosen model can be set as the inspection model on either engine, and Undo restores the previous model and engine. Verified on the synthetic washer dataset only.
- **0.4.2** — Extends the edge inference runtime (`Runtime/Edge`) for operation: a staged frame pipeline, a fallback chain (TensorRT, OpenVINO on the CPU, then a rule check that holds parts for manual inspection), quality, GPU and alert monitoring, a release registry with shadow comparison, a promotion gate and rollback, case capture for relabeling, OPC UA certificate security, per-line parameter templates, and a native C++/CUDA path. The worker now reconnects when the requester link drops. Desktop application behavior and file formats are unchanged; the runtime is still tested only against a simulator and synthetic data.
- **0.4.1** — Adds a separate edge inference runtime (`Runtime/Edge`). A prepared YOLO detection model is exported to ONNX and runs in a Linux/WSL2 GPU container with ONNX Runtime or TensorRT FP32, FP16, or INT8 engines. Verdicts are sent over Modbus TCP or OPC UA, and inspection latency p99 is shown in Prometheus and Grafana. Desktop application behavior and file formats are unchanged. The runtime has been tested only against a simulator; Machine Studio integration is not yet verified.
- **0.4.0** — Opt-in TCP inbox for received-image label review, plus UI refinements

## Part of OpenVisionLab

| Project | What it does |
| --- | --- |
| [2D Workbench](https://github.com/Noah8218/OpenVisionLab) | Rule-based 2D inspection recipes |
| [3D Studio](https://github.com/Noah8218/OpenVisionLab-3D-Studio) | 3D teaching, Thickness and Warpage |
| [Labeling Studio](https://github.com/Noah8218/OpenVisionLab-Labeling-Studio) | Labeling, training and model comparison |
| [Machine Studio](https://github.com/Noah8218/OpenVisionLab-Machine-Studio) | Machine simulation before hardware |
| [Vision SDK](https://github.com/Noah8218/OpenVisionLab-Vision-SDK) | Shared C# inspection library |

## License

Distributed under the [MIT License](LICENSE). Preserve the copyright and license notices in [LICENSE](LICENSE), [NOTICE](NOTICE), and [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) when copying or distributing the software.

Copyright (c) 2026 최노아 (Noah-Choi)
