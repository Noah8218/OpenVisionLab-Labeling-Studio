# OpenVisionLab Labeling Studio

Windows PC 한 대에서 산업 이미지에 라벨을 붙이고, 학습한 모델들이 어떤 결함을 놓쳤는지 비교합니다. Smart Mask로 윤곽을 잡은 뒤 필요한 부분만 직접 다듬어 저장할 수 있습니다.

[![버전 0.5.0](https://img.shields.io/badge/version-0.5.0-blue)](Directory.Build.props)
![Windows 10/11 x64](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-blue)
![.NET 8](https://img.shields.io/badge/.NET-8-512BD4)
[![MIT License](https://img.shields.io/badge/license-MIT-green)](LICENSE)
[![공개 저장소 CI](https://img.shields.io/github/actions/workflow/status/Noah8218/OpenVisionLab-Labeling-Studio/ci.yml?branch=main&label=public%20CI)](https://github.com/Noah8218/OpenVisionLab-Labeling-Studio/actions/workflows/ci.yml)

[English](README.md) | 한국어

![Smart Mask로 캡슐을 한 알씩 확정해 파란 마스크가 20개까지 늘어나고, 사진을 다시 열어 저장 결과를 확인하는 모습](docs/tutorial/images/readme/ko/hero-smart-mask.gif)

**사진 한 장에 캡슐 20개, 한 알마다 마스크 하나.** 캡슐 하나를 박스로 감싸면 Smart Mask가 윤곽을 제안합니다. 경계를 확인하고 **Enter**로 확정하면 파란색 마스크가 하나씩 늘어납니다. 20개를 모두 저장한 뒤 같은 사진을 다시 열어 확인합니다.

[12초 영상 보기](docs/tutorial/images/readme/ko/hero-smart-mask.mp4) · [빌드하고 시작하기](#3단계로-시작하기) · 실제 앱에서 VisA 사진을 라벨링한 주요 장면을 이어 붙였습니다. 드래그 중간 동작과 대기 시간은 생략했습니다.

## 지원 작업

| 객체 탐지 | 세그멘테이션 | 이상 탐지 |
| --- | --- | --- |
| [![PCB의 휜 핀을 감싼 박스](docs/tutorial/images/readme/ko/detection-washer.png)](#객체-탐지) | [![캡슐 두 개를 분리하는 마스크 보정](docs/tutorial/images/readme/ko/segmentation-bubble.png)](#세그멘테이션과-smart-mask) | [![캡슐 사진별 판정 상태](docs/tutorial/images/readme/ko/anomaly-grid-disk.png)](#이상-탐지) |
| **정답:** 축 정렬 박스 | **정답:** 폴리곤과 픽셀 마스크 | **정답:** 이미지별로 확인한 OK/NG 판정 |
| **모델:** YOLOv5, YOLOv8, YOLO11 | **모델:** YOLOv8-seg, YOLO11-seg, U-Net | **모델:** YOLOv8/YOLO11 분류, PatchCore(시범 기능) |

**3D 라벨링**도 지원합니다. 3D 뷰어 구성 요소를 설치하면 C3D 높이맵 마스크를 편집하거나 지원되는 ASCII PLY·PCD 점군에서 선택한 점에 라벨을 붙일 수 있습니다. 원본 스캔은 그대로 유지됩니다.

## 작업 흐름

**Dataset → Labeling → Training → Model Comparison → Inference**

레시피에서 이미지 폴더와 클래스, 데이터 분할을 정합니다. 라벨을 저장한 뒤 같은 데이터로 두 모델을 학습합니다. 두 모델의 판정이 다르면 해당 사진을 라벨링 화면에서 확인하고 비교 화면으로 돌아옵니다. 정답을 수정해 저장한 경우에는 다시 평가한 뒤 검사 모델을 지정합니다.

## AI는 후보만 만든다

AI 결과는 검토할 후보입니다.<br>
후보를 확정해 작업 라벨에 반영하고, 라벨은 따로 저장합니다.<br>
학습이 끝나도 직접 지정하기 전까지는 기존 검사 모델을 유지합니다.

## 작업별 상세

### 객체 탐지

![VisA PCB1의 휜 핀과 주변 정상 핀을 확대해 휜 핀 하나만 박스로 표시한 화면](docs/tutorial/images/readme/ko/detection-washer.png)

VisA PCB1의 `002.JPG`를 확대한 화면입니다. 주변의 곧은 핀과 비교해 보세요. 휜 핀 하나를 감싼 박스는 데이터셋 저자가 제공한 결함 마스크로 만든 정답 라벨입니다.

실제 객체나 결함을 감싸는 박스를 그리고 클래스와 영역을 확인한 뒤 **라벨 저장**을 누릅니다.
한 모서리에서 반대쪽 모서리까지 드래그하거나 위, 아래, 왼쪽, 오른쪽 끝을 차례로 찍어 축에 평행한 박스를 만듭니다.

- **위치가 같을 때**는 **이전 좌표로 복사**를 누릅니다. 이전 사진에 저장한 라벨이 같은 위치에 들어갑니다.
- **위치가 조금 달라졌을 때**는 **이전 박스 위치 찾기**를 누릅니다. 이전 사진에 저장된 박스가 하나이고 현재 사진에 라벨이나 미저장 편집이 없어야 합니다. 이전 박스와 겹치는 범위에서 찾은 위치를 확인하고 **찾은 위치 적용**을 누른 뒤 저장합니다.
- **대상이 없을 때**는 **객체 없음**으로 표시합니다.

**1–9**로 클래스를 선택하고 **Ctrl+Enter**로 저장한 뒤 다음 이미지로 이동합니다.

### 세그멘테이션과 Smart Mask

![왼쪽 캡슐에 포함점, 오른쪽 캡슐에 제외점을 찍은 Smart Mask 화면](docs/tutorial/images/readme/ko/segmentation-bubble.png)

VisA 캡슐 사진 `002.JPG`에서 캡슐 하나의 전체 윤곽을 따는 예입니다. 초록색 점으로 왼쪽 캡슐을 남기고 빨간색 점으로 오른쪽 캡슐을 뺍니다. 이 마스크는 작업자가 앱에서 만들었습니다. VisA 저자가 제공한 원본 마스크는 결함 부위를 표시합니다.

1. **시작 박스 그리기** · 세그멘테이션 레시피의 **라벨링 옵션**에서 **자동 윤곽**을 켜고 시작 박스를 그리면 MobileSAM 후보가 생성됩니다.
2. **경계 보정** · 후보에서 포함할 지점은 클릭하고 제외할 지점은 Alt+클릭합니다. 점을 하나 추가할 때마다 마스크를 다시 계산합니다. **전체**를 고르면 다음 점으로 마스크 전체를 보정합니다. **부분**은 그 점과 연결된 영역만 더하거나 빼고, 직접 수정한 픽셀을 유지합니다.
3. **후보 비교** · **이전**과 **다음**으로 보정 단계를 오가며 확인합니다. 두 후보가 모두 있으면 **기본 보정**과 **직전 마스크 반영**을 비교합니다. 브러시나 지우개로 후보 경계를 직접 다듬을 수도 있습니다.
4. **확정과 저장** · 표시된 마스크는 **라벨 확정**으로 작업 라벨에 반영한 뒤 **라벨 저장**으로 정답 파일에 기록합니다. 확정할 필요가 없는 후보는 후보 검토에서 **건너뛰기**를 누릅니다. **Ctrl+Enter**는 저장 후 다음 미완료 이미지로 이동합니다.

후보를 생성하거나 보정하거나 전환해도 정답 파일은 그대로 유지됩니다. 폴리곤, 브러시, 지우개로 직접 라벨을 그릴 수도 있습니다.


### 이상 탐지

![VisA 캡슐 사진 048.JPG의 누출 부위를 확대한 화면과 왼쪽 이미지 목록의 판정 상태](docs/tutorial/images/readme/ko/anomaly-grid-disk.png)

VisA 캡슐 사진 `048.JPG`에서 누출 부위를 확대했습니다. 저자는 이 사진 전체를 이상으로 분류했습니다. 왼쪽 목록에는 저자의 분류에 따라 정상 4장과 이상 4장을 표시했고, 나머지 4장은 아직 판정하지 않았습니다.

**정상 (OK)** 또는 **이상 (NG)** 버튼을 누르면 이미지 판정을 저장하고 다음 미판정 이미지로 이동합니다.
박스와 마스크는 선택 사항입니다. **G**로 이미지 목록을 그리드 보기로 전환합니다.
YOLOv8/YOLO11 분류는 OK와 NG 예시를 모두 사용하며, PatchCore는 정상으로 확인한 이미지로 학습합니다.
PatchCore는 이미지 판정, 점수/임계값, 위치 후보와 히트맵을 반환합니다. **히트맵 보기**는 라벨, 후보, 모델을 바꾸지 않는 읽기 전용 확인 창을 엽니다.

## 3단계로 시작하기

1. `https://github.com/Noah8218/OpenVisionLab-Labeling-Studio.git`를 복제하고 저장소 폴더를 엽니다.
2. [소스에서 빌드](#소스에서-빌드)의 두 명령으로 앱을 빌드하고 실행합니다.
3. 객체 탐지 레시피를 만들고 `datasets/object-detection/coco128/coco128/images/train2017`을 원본 이미지 폴더로 지정합니다. 별도의 빈 출력 폴더와 클래스를 설정한 뒤 라벨링 화면을 엽니다. 샘플의 라이선스는 [포함된 안내](datasets/object-detection/coco128/coco128/README.txt)를 확인하세요.

Python 실행 환경과 가중치는 학습, 추론, MobileSAM 보조 기능의 모델별 요구 사항입니다. 수동 라벨링에는 필요하지 않습니다.

## 빠른 시작

1. 레시피를 만들고 객체 탐지, 세그멘테이션, 이상 탐지 중 목적을 선택합니다.
2. 원본 이미지 폴더와 별도의 레시피 출력 폴더를 지정하고 클래스 이름과 순서를 확인합니다.
3. Labeling에서 라벨을 작성하거나 확인한 뒤 라벨 또는 OK/NG 판정을 저장합니다.
4. 학습 화면에서 모델 실행 환경을 선택하고 데이터셋 점검과 학습 설정 확인을 마친 뒤 학습을 시작합니다.
5. 같은 평가 조건으로 학습 결과를 비교합니다. 검사 모델로 직접 지정하고 설정을 저장합니다.
6. 추론 화면에서 모델과 이미지를 확인한 뒤 추론을 실행합니다. AI 후보 검토에서 **Class**와 **Confidence**로 표시할 후보를 고릅니다. 일괄 확정은 현재 표시된 후보 중 확정할 수 있는 항목에만 적용됩니다. 확정한 라벨은 라벨링 화면에서 저장합니다.

전체 작업 순서는 [단계별 사용자 매뉴얼](docs/tutorial/README.md), [화면 가이드](docs/tutorial/labeling-workbench-tutorial.html), [단일 파일 가이드](docs/tutorial/labeling-workbench-tutorial-standalone.html)를 참고하세요.

## 설치와 요구 사항

- Windows 10/11 x64, .NET 8과 WPF 기반이며, 작업자 한 명이 한 PC에서 쓰는 환경입니다.
- 소스 빌드에는 [global.json](global.json)이 고정한 .NET SDK **8.0.421**, 제공 스크립트에는 PowerShell이 필요합니다.
- SharpGL 뷰어가 요구하는 framebuffer 함수를 지원하는 그래픽 드라이버가 필요합니다.
- 학습, 추론, MobileSAM 보조 기능에는 모델별 로컬 Python 실행 환경과 가중치가 필요합니다.

아래 명령으로 소스를 빌드합니다. 저장소의 `dll`, 로컬 `OpenVisionLab` 라이브러리, `third_party` 파일, 그리고 버전이 맞는 OpenCvSharp 관리 DLL과 네이티브 DLL을 함께 두세요. [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt)를 참고하세요. 개인 실행 환경 경로는 커밋하지 않는 `config/labeling-runtime.local.json`에서 관리합니다.

## 하나의 레시피, 여러 모델

레시피는 원본 이미지, 기준 클래스 순서, 정답, train/valid/test 소속과 데이터, 설정, 모델의 출처를 담고 있어, 어느 모델로 학습하든 같은 기준을 씁니다.
레시피를 저장하거나 학습을 시작하면 내용 기반 `dsv2-...` 데이터 버전과 SHA-256 식별값을 기록합니다. 내용이 같으면 버전을 다시 쓰고, 라벨이나 분할이 바뀌면 새 버전을 만듭니다.
데이터셋 화면은 기록된 버전을 표시하고 학습 모델 이력은 사용한 버전을 기록합니다.
**Training** 화면의 **Runtime** 탭에서 등록된 모델을 선택하면 Python 실행 파일, 실행 환경 폴더와 통신 스크립트가 함께 전환됩니다. 최초 자동 탐색에 실패하면 실행 환경 폴더를 지정합니다.

같은 데이터 버전, 클래스, 분할, 평가 설정으로 모델을 비교합니다. 조건이 다르면 비교 화면에 차이가 표시됩니다. 두 모델의 판정이 다르면 **라벨링에서 확인**으로 정답을 살펴보고 **모델 비교로 돌아가기**를 누릅니다. 정답을 수정해 저장했거나 평가 결과가 최신 상태가 아니면, **모델 재평가**를 실행한 뒤 검사 모델을 지정합니다.

![오류 사진을 골라 PCB 원본과 정답 라벨을 확인한 뒤 같은 비교 화면으로 돌아오는 과정](docs/tutorial/images/readme/ko/multimodel-comparison.gif)

**두 모델 모두 불량으로 판정한 기판에서 어느 결함을 놓쳤을까요?** 시험 사진 442장 중 미검이나 과검이 있는 32장만 골라 봅니다. `003.JPG`를 라벨링 화면에서 열고 박스를 잠시 숨기면 탄 자국이 드러납니다. 비교 화면으로 돌아오면 같은 사진과 필터가 유지됩니다. [10.8초 영상 보기](docs/tutorial/images/readme/ko/multimodel-comparison.mp4) · 저장된 평가 결과를 사용했고 대기 시간은 생략했습니다.

## 실제 PCB 이미지 결과

**미검을 줄일지, 과검을 줄일지에 따라 선택이 달라집니다.** 불량 사진 40장 중 YOLOv8n은 3장, YOLO11n은 8장을 놓쳤습니다. 정상 사진 402장 중 불량으로 잘못 판정한 사진은 각각 4장과 1장이었습니다.

VisA PCB4의 실제 PCB 사진 1,105장(1358×1104)으로 위 흐름을 끝까지 실행했습니다. 결함 마스크로 만든 박스를 YOLO 라벨로 가져오고, 데이터셋이 정한 분할(테스트: 불량 40장, 정상 402장)을 그대로 썼습니다. 앱에서 YOLOv8n과 YOLO11n을 학습해 테스트 분할로 비교하고, 엣지 실행 구성에서 TensorRT 엔진으로 바꿨습니다.

| 모델 | mAP50 (앱 모델 비교) | 미검 | 과검 | TensorRT FP16 GPU 계산 시간 |
| --- | ---: | ---: | ---: | ---: |
| YOLOv8n | 0.747 | 3 / 40장 | 4 / 402장 | 0.76 ms |
| YOLO11n | 0.723 | 8 / 40장 | 1 / 402장 | 0.82 ms |

![두 모델 모두 단자의 오염을 찾았고 오른쪽 위 탄 자국은 YOLOv8n만 검출한 결과](docs/tutorial/images/readme/visa-pcb4-test-result.png)

두 모델 모두 VisA PCB4 테스트 사진 `003.JPG`를 불량으로 판정했습니다. 같은 부분을 잘라 비교하면 YOLOv8n은 결함 두 개를 모두 찾았고, YOLO11n은 단자의 오염만 찾고 오른쪽 위 탄 자국을 놓쳤습니다. 실선 박스와 숫자는 검출 위치와 신뢰도를, 점선 박스는 놓친 결함을 나타냅니다.

신뢰도 기준은 0.25, 입력 크기는 960 px이며 RTX 4070 SUPER를 사용했습니다. 데이터셋 한 종류의 불량 사진 40장으로 생산 현장의 정확도를 판단할 수는 없습니다.

캡슐과 PCB 사진은 [VisA](https://github.com/amazon-science/spot-diff)(Yang Zou 외, ECCV 2022)에서 가져왔으며 [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/)을 따릅니다. 예시에서는 사진 일부를 잘라 쓰고 작업 라벨, 저자의 마스크로 만든 박스와 모델 예측 결과를 표시했습니다.

## 소스에서 빌드

Windows 10/11 x64, .NET SDK **8.0.421**, PowerShell이 필요합니다.

```powershell
dotnet build .\OpenVisionLab.LabelingStudio.sln -c Debug -p:Platform=x64
.\scripts\start-labeling-workbench.ps1 -AppMode Debug
```

빌드, 실행, 패키지 검증, 환경 점검, CI의 자세한 내용은 [빌드와 실행 안내(영문)](docs/tutorial/BUILD_AND_RUNTIME.md)를 참고하세요.

## 개발자용

<details>
<summary>빌드, 실행, 배포 검증, 환경 점검, CI</summary>

### 빌드 명령

Visual Studio에서 `OpenVisionLab.LabelingStudio.sln`을 열고 `OpenVisionLab.LabelingStudio`를 시작 프로젝트로 선택한 뒤 x64로 빌드합니다. 솔루션에는 공용 라이브러리 프로젝트도 포함되어 있습니다.

```powershell
dotnet build .\OpenVisionLab.LabelingStudio.csproj -c Release -p:Platform=x64
```

### 실행

Debug 빌드 실행:

```powershell
dotnet build .\OpenVisionLab.LabelingStudio.sln -c Debug -p:Platform=x64
.\scripts\start-labeling-workbench.ps1 -AppMode Debug
```

로컬 Release 번들 게시 및 실행:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\publish-win-x64.ps1 -Configuration Release
.\scripts\start-labeling-workbench.ps1 -AppMode Publish
```

로컬 빌드 폴더는 `artifacts\publish\Release\win-x64\0.5.0`입니다. 폴더명은 빌드 설정의 `VersionPrefix`를 따릅니다. ZIP 파일은 새 폴더에 풀고 소스, 빌드 정보와 파일별 SHA-256을 확인한 뒤 `OpenVisionLab Labeling Studio.exe`를 실행합니다.

기본 런처는 `Directory.Build.props`의 `VersionPrefix`로 Publish 폴더를 찾으므로 기본 번들에는 로컬 설정이 필요하지 않습니다. 지정한 `-ConfigPath`, `config/labeling-runtime.local.json`, 예제 설정 순서로 적용합니다. 사용자 지정 번들은 [런처 설정](docs/tutorial/BUILD_AND_RUNTIME.md#launcher-configuration)을 참고하세요.

### 배포 검증

기존 패키지를 변경하지 않고 검증합니다.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\publish-win-x64.ps1 -Configuration Release -ReleaseVersion 0.5.0 -VerifyOnly
```

### 환경 점검 CLI
실행 파일이 있는 폴더에서 다음 명령을 실행합니다.

```powershell
& '.\OpenVisionLab Labeling Studio.exe' --environment-self-test --json
```

읽기 전용 점검은 WPF 시작 전에 실행하며 JSON 문서 하나를 출력합니다. PowerShell 자동화에서는 표준 출력을 파일로 돌리고 `Start-Process -Wait`로 기다립니다. 종료 코드는 `0`(준비됨), `2`(확인 필요), `64`(잘못된 인자), `70`(점검 실패)입니다.

### CI

[Windows CI](.github/workflows/ci.yml)는 README와 Windows 애플리케이션 빌드, 공백을 검사합니다. 실행별 검사와 산출물은 워크플로에서 확인할 수 있습니다. GPU 검증에는 선택한 실행 환경, 가중치, 데이터가 필요합니다.

샘플 안내: `datasets/object-detection/coco128/coco128/README.txt`, [Python TCP 프로토콜과 mock client 예제](samples/python_protocol/README.md).

</details>

## 문서

- [사용자 매뉴얼](docs/tutorial/README.md), [화면 가이드](docs/tutorial/labeling-workbench-tutorial.html), [단일 파일 가이드](docs/tutorial/labeling-workbench-tutorial-standalone.html)
- [빌드와 개발 안내(영문)](docs/tutorial/BUILD_AND_RUNTIME.md), [버전 이력](RELEASE_NOTES.md)

## 알려진 한계

- 설치 프로그램과 코드 서명 패키지가 없으며, 깨끗한 PC에서 설치, 업그레이드, 제거를 확인하지 않았습니다. self-contained 번들도 호환되는 그래픽 환경이 필요하며 기본 디스플레이나 가상 디스플레이에서는 동작하지 않을 수 있습니다.
- 모델 실행 환경과 가중치는 별도 준비가 필요할 수 있으며 승인 없이 다운로드하지 않습니다. 모델 지원에는 클래스, 분할, 출력 매핑이 맞는 등록 어댑터가 필요합니다.
- 이 PC에서 기능을 확인한 결과로 생산 정확도, 장시간 안정성, 택트 타임을 말할 수는 없습니다. PatchCore는 정상 이미지로만 학습하는 시범 기능입니다.
- AI 결과는 후보입니다. 후보 확정과 라벨 저장은 따로 하며, 자동 확정이나 자동 저장, 텍스트나 음성으로 하는 라벨링은 지원하지 않습니다.
- 클라우드 계정, 팀 권한, 배포 파이프라인, 카메라와 PLC 제어는 현재 제품 범위가 아닙니다.

아카이브, 복구, 진단, 이상 탐지 정답, MobileSAM의 세부 제한은 [실행 안내의 Limitations](docs/tutorial/BUILD_AND_RUNTIME.md#limitations)에 있습니다.

## 버전

현재 버전 **0.5.0** · [버전 원본](Directory.Build.props) · [버전 이력](RELEASE_NOTES.md)

Smart Mask에서 필요한 부분만 보정할 수 있습니다. 박스 라벨은 이전 사진과 비교해 달라진 위치를 미리 확인할 수 있습니다. 정답을 고친 뒤 비교 화면으로 돌아가 모델을 다시 평가할 수 있습니다. 긴 이미지 목록에서 한 장을 완료하거나 미완료로 돌리면 해당 행만 갱신합니다.

- **0.4.5** — 캡슐 20개를 한 장에서 라벨링하는 예시로 README를 갱신했습니다. 앱의 동작은 그대로입니다.
- **0.4.4** — 라벨 가져오기에서 고른 분할을 가져온 이미지의 배정으로 저장해, 레시피를 다시 열어도 비율로 다시 나누지 않습니다. README에 실제 PCB 이미지(VisA PCB4) 결과를 더했습니다.
- **0.4.3** — 여러 YOLOv8/YOLO11 모델을 같은 데이터로 한 대기열에서 차례로 학습하고, 대기열이 끝나면 테스트 분할로 평가합니다. 모델 비교는 A와 B의 차이, 클래스별 AP, 신뢰도별 F1과 재현율, 이미지별 판정 일치를 보여 주고, 같은 데이터 버전에서 평가한 모델 중 하나를 추천합니다. 고른 모델은 두 엔진 중 어느 쪽에서든 검사 모델로 지정할 수 있고, 되돌리기는 이전 모델과 엔진을 함께 복원합니다. 테스트용 와셔 데이터로만 확인했습니다.
- **0.4.2** — 엣지 추론 실행 구성(`Runtime/Edge`)에 운영 기능을 더했습니다. 단계별 프레임 파이프라인, 대체 경로(TensorRT, CPU의 OpenVINO, 부품을 수동 검사로 보류하는 룰 검사), 품질과 GPU 지표, 알람, shadow 비교와 승격 관문과 롤백을 갖춘 릴리스 관리, 재라벨링용 사례 캡처, OPC UA 인증서 보안, 라인별 파라미터 템플릿, C++/CUDA 실행 경로가 들어갔습니다. 요청 측 연결이 끊겨도 워커가 다시 접속합니다. 데스크톱 앱의 동작과 파일 형식은 바뀌지 않았고, 이 구성은 아직 시뮬레이터와 테스트용 데이터로만 확인했습니다.
- **0.4.1** — 별도 엣지 추론 실행 구성(`Runtime/Edge`)을 추가했습니다. 준비한 YOLO 탐지 모델을 ONNX로 내보내고, Linux/WSL2 GPU 컨테이너에서 ONNX Runtime 또는 TensorRT FP32, FP16, INT8 엔진으로 추론합니다. 판정은 Modbus TCP나 OPC UA로 전송하고, 검사 지연 p99는 Prometheus와 Grafana로 표시합니다. 데스크톱 앱의 동작과 파일 형식은 바뀌지 않았습니다. 이 구성은 시뮬레이터로만 확인했으며 Machine Studio 연동은 아직 확인하지 않았습니다.
- **0.4.0** — 수신 이미지 라벨 검토를 위한 선택형 TCP 수신함과 화면 개선

## OpenVisionLab 프로젝트

| 프로젝트 | 역할 |
| --- | --- |
| [2D Workbench](https://github.com/Noah8218/OpenVisionLab) | 규칙 기반 2D 검사 Recipe |
| [3D Studio](https://github.com/Noah8218/OpenVisionLab-3D-Studio) | 3D 티칭, Thickness와 Warpage 측정 |
| [Labeling Studio](https://github.com/Noah8218/OpenVisionLab-Labeling-Studio) | 라벨링, 학습과 모델 비교 |
| [Machine Studio](https://github.com/Noah8218/OpenVisionLab-Machine-Studio) | 하드웨어 준비 전 장비 시뮬레이션 |
| [Vision SDK](https://github.com/Noah8218/OpenVisionLab-Vision-SDK) | 공용 C# 검사 라이브러리 |

## 라이선스

[MIT License](LICENSE)로 배포합니다. 소프트웨어를 복사하거나 배포할 때 [LICENSE](LICENSE), [NOTICE](NOTICE), [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt)의 저작권과 라이선스 고지를 유지하세요.

Copyright (c) 2026 최노아 (Noah-Choi)
