using MvcVisionSystem._3._Communication.TCP;
using MvcVisionSystem.Yolo;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace MvcVisionSystem._1._Core
{
    public sealed class YoloTrainingWorkflowService
    {
        private readonly YoloTrainingDatasetPreparationService datasetPreparationService =
            new YoloTrainingDatasetPreparationService();

        public const string AnomalyClassificationRuntimeError =
            YoloTrainingDatasetPreparationService.AnomalyClassificationRuntimeError;

        public string LastPreparationFailureMessage { get; private set; } = string.Empty;

        public string LastTrainingRunId { get; private set; } = string.Empty;

        public static bool CanUseQueuedTrainingModel(PythonModelSettings settings, LabelingDatasetPurpose purpose, PythonCommunicationStatus status, string modelEngine, string weightsName, bool requireLocalWeights = true)
        {
            if (settings == null || !PythonModelRuntimeLockManifestService.ValidateIfConfigured(settings, RuntimeLockOperation.Training).IsValid) return false;
            string connected = PythonModelSettings.NormalizeModelEngine(settings.ModelEngine), selected = PythonModelSettings.NormalizeModelEngine(modelEngine);
            if (ModelAdapterCatalogService.FindTask(selected, purpose)?.CanTrain != true
                || string.Equals(Path.GetExtension(weightsName?.Trim()), ".onnx", StringComparison.OrdinalIgnoreCase)) return false;
            if (connected == selected) return true;
            if (connected is not (PythonModelSettings.EngineYoloV8 or PythonModelSettings.EngineYolo11) || selected is not (PythonModelSettings.EngineYoloV8 or PythonModelSettings.EngineYolo11)) return false;
            IEnumerable<string> taskModels = purpose switch { LabelingDatasetPurpose.Segmentation => status?.WorkerSegmentationModels, LabelingDatasetPurpose.AnomalyDetection => status?.WorkerClassificationModels, _ => status?.WorkerDetectionModels };
            bool Supports(IEnumerable<string> values) => values?.Any(value => PythonModelSettings.NormalizeModelEngine(value) == selected) == true;
            return status?.IsClientConnected == true && Supports(status.WorkerTrainingModels) && Supports(taskModels)
                && (!requireLocalWeights || !string.IsNullOrWhiteSpace(weightsName) && status.WorkerRuntimeReadyTrainingWeights?.Any(path => string.Equals(Path.GetFileName(path), weightsName, StringComparison.OrdinalIgnoreCase)) == true);
        }

        public bool TryStartTraining(
            LabelingProjectData data,
            PythonModelCommunication communication,
            string runName = "",
            string recipeName = "",
            string runId = "",
            TrainingSettings settingsOverride = null,
            string weightsOverride = "",
            string sourceDatasetVersionId = "",
            string sourceDatasetContentSha256 = "",
            bool updateRecipeManifest = true,
            string modelEngineOverride = "")
        {
            LabelingProjectSettings project = data?.ProjectSettings;
            PythonModelRuntimeLockPreflightResult review = PythonModelRuntimeLockManifestService.ValidateIfConfigured(
                project?.PythonModel, RuntimeLockOperation.Training);
            if (!review.IsValid)
            {
                LastPreparationFailureMessage = review.Summary;
                return false;
            }

            LabelingDatasetPurpose purpose = project?.ExternalYoloDataset?.UseForTraining == true
                ? project.ExternalYoloDataset.DatasetPurpose
                : project?.DatasetPurpose ?? LabelingDatasetPurpose.ObjectDetection;
            string engine = project?.PythonModel?.ModelEngine;
            string selected = string.IsNullOrWhiteSpace(modelEngineOverride) ? engine : modelEngineOverride;
            if (ModelAdapterCatalogService.FindTask(engine, purpose)?.CanTrain != true
                || ModelAdapterCatalogService.FindTask(selected, purpose)?.CanTrain != true
                || string.Equals(Path.GetExtension(weightsOverride?.Trim()), ".onnx", StringComparison.OrdinalIgnoreCase))
            {
                LastPreparationFailureMessage = $"Training is unsupported for the selected model or weights ({selected}, {purpose}).";
                return false;
            }

            if (!TryPrepareTrainingDataset(data, out YoloTrainingDatasetRequest trainingRequest))
            {
                return false;
            }

            if (communication == null)
            {
                AppLog.ABNORMAL("YOLO 학습 통신이 초기화되지 않았습니다.");
                return false;
            }

            RecipeDatasetVersionSnapshot recipeSnapshot = null;
            if (!trainingRequest.IsExternalSource)
            {
                try
                {
                    recipeSnapshot = RecipeDatasetVersionService.CreateSnapshot(data);
                    trainingRequest.DatasetVersionId = recipeSnapshot.DatasetVersionId;
                    trainingRequest.DatasetContentSha256 = recipeSnapshot.ContentSha256;
                    if (updateRecipeManifest && !string.IsNullOrWhiteSpace(recipeName))
                    {
                        LabelingDatasetManifestService.Save(data, recipeName, recipeSnapshot);
                    }
                }
                catch (Exception ex) when (ex is IOException
                    || ex is UnauthorizedAccessException
                    || ex is ArgumentException
                    || ex is InvalidDataException)
                {
                    LastPreparationFailureMessage = "Recipe Dataset Version v2 capture failed: " + ex.Message;
                    AppLog.ABNORMAL(LastPreparationFailureMessage);
                    return false;
                }
            }

            TrainingSettings training = settingsOverride ?? data.GetTrainingSettings();
            PythonModelSettings modelSettings = data?.ProjectSettings?.PythonModel;
            string model = string.IsNullOrWhiteSpace(modelEngineOverride) ? modelSettings?.GetProtocolModelName() ?? "yolov5" : new PythonModelSettings { ModelEngine = modelEngineOverride }.GetProtocolModelName();
            string weightFile = string.IsNullOrWhiteSpace(weightsOverride) ? ResolveTrainingWeightFile(training.Weight, model, trainingRequest.Task) : weightsOverride.Trim();
            if (!string.IsNullOrWhiteSpace(modelEngineOverride) && !CanUseQueuedTrainingModel(modelSettings, purpose, communication.GetStatusSnapshot(), modelEngineOverride, weightFile))
            {
                LastPreparationFailureMessage = "The connected worker no longer supports this selected training model or its local weights.";
                return false;
            }
            if (!TryResolveTrainingRunId(runId, out string trainingRunId))
            {
                LastPreparationFailureMessage = "학습 Run ID는 영문, 숫자, '-' 또는 '_'만 사용할 수 있습니다.";
                AppLog.ABNORMAL(LastPreparationFailureMessage);
                return false;
            }

            string trainingRunName = runName?.Trim() ?? string.Empty;
            bool sent = communication.SendTrainingData(
                PythonModelCommunication.CommandLearning.StartTraining.ToString(),
                training.ImageSize.ToString(),
                training.Batch.ToString(),
                training.Epoch.ToString(),
                $"{training.Cfg}.yaml",
                weightFile,
                trainingRequest.DataPath,
                model,
                trainingRequest.Task,
                trainingRunName,
                trainingRunId);

            if (!sent)
            {
                AppLog.ABNORMAL("Python 모델 클라이언트가 연결되지 않아 학습 시작 명령을 보내지 못했습니다.");
            }
            else
            {
                data.ProjectSettings.TrainingGuide.LastTrainingDatasetVersionId =
                    string.IsNullOrWhiteSpace(sourceDatasetVersionId) ? trainingRequest.DatasetVersionId ?? string.Empty : sourceDatasetVersionId;
                data.ProjectSettings.TrainingGuide.LastTrainingDatasetContentSha256 =
                    string.IsNullOrWhiteSpace(sourceDatasetContentSha256) ? trainingRequest.DatasetContentSha256 ?? string.Empty : sourceDatasetContentSha256;
                data.ProjectSettings.TrainingGuide.LastTrainingRunId = trainingRunId;
                data.ProjectSettings.TrainingGuide.LastTrainingRunName = trainingRunName;
                LastTrainingRunId = trainingRunId;
                if (trainingRequest.IsExternalSource)
                {
                    YoloExternalDatasetIntakeService.RecordTrainingRequest(
                        data?.ProjectSettings?.ExternalYoloDataset,
                        data?.ProjectSettings?.PythonModel,
                        model,
                        trainingRequest.Task,
                        weightFile,
                        trainingRunName,
                        trainingRequest.SourceFingerprintSha256,
                        trainingRequest.RuntimeDataYamlFilePath,
                        trainingRunId);
                }
            }

            return sent;
        }

        private static bool TryResolveTrainingRunId(string requestedRunId, out string runId)
        {
            string trimmed = requestedRunId?.Trim() ?? string.Empty;
            if (trimmed.Length == 0)
            {
                runId = Guid.NewGuid().ToString("N");
                return true;
            }

            if (trimmed.Length > 64)
            {
                runId = string.Empty;
                return false;
            }

            foreach (char character in trimmed)
            {
                bool isAsciiLetter = character >= 'A' && character <= 'Z'
                    || character >= 'a' && character <= 'z';
                bool isDigit = character >= '0' && character <= '9';
                if (!isAsciiLetter && !isDigit && character != '-' && character != '_')
                {
                    runId = string.Empty;
                    return false;
                }
            }

            runId = trimmed;
            return true;
        }

        public bool TryStopTraining(
            PythonModelCommunication communication,
            YoloPythonClientProcessService processService = null,
            CancellationToken cancellationToken = default,
            string runId = null)
        {
            if (communication == null)
            {
                AppLog.ABNORMAL("YOLO 학습 통신이 초기화되지 않았습니다.");
                return false;
            }

            communication.MarkTrainingStopRequested(runId);
            bool sent = communication.SendStopTraining();
            if (!sent)
            {
                AppLog.ABNORMAL("Python 모델 클라이언트가 연결되지 않아 학습 중지 명령을 보내지 못했습니다.");
            }
            else if (communication.WaitForTrainingStop(TimeSpan.FromSeconds(30), cancellationToken))
            {
                return true;
            }

            if (processService == null)
            {
                AppLog.ABNORMAL("Python 모델 클라이언트가 학습 중지 확인을 반환하지 않았습니다.");
                return false;
            }

            bool processStopped = processService.StopAndWait(TimeSpan.FromSeconds(5));
            if (processStopped)
            {
                communication.MarkTrainingStopped(
                    sent
                        ? "학습 중지 응답 시간 초과 후 Python 프로세스를 종료했습니다."
                        : "학습 중지 명령 전송 실패 후 소유 Python 프로세스를 종료했습니다.");
            }
            else
            {
                AppLog.ABNORMAL("Python 모델 클라이언트 프로세스의 종료를 확인하지 못했습니다.");
            }

            return processStopped;
        }

        public bool TryPrepareTrainingDataset(LabelingProjectData data)
        {
            return TryPrepareTrainingDataset(data, out _);
        }

        private bool TryPrepareTrainingDataset(LabelingProjectData data, out YoloTrainingDatasetRequest trainingRequest)
        {
            bool prepared = datasetPreparationService.TryPrepare(data, out trainingRequest);
            LastPreparationFailureMessage = datasetPreparationService.LastPreparationFailureMessage;
            return prepared;
        }

        private static string ResolveTrainingWeightFile(string weight, string model, string task)
        {
            string normalizedModel = (model ?? string.Empty).Trim().ToLowerInvariant();
            string normalizedTask = (task ?? string.Empty).Trim().ToLowerInvariant();
            if (normalizedModel == "yolo11")
            {
                return normalizedTask == "segment"
                    ? "yolo11n-seg.pt"
                    : normalizedTask == "classify"
                        ? "yolo11n-cls.pt"
                        : "yolo11n.pt";
            }

            if (normalizedModel == "yolov8")
            {
                return normalizedTask == "segment"
                    ? "yolov8n-seg.pt"
                    : normalizedTask == "classify"
                        ? "yolov8n-cls.pt"
                        : "yolov8n.pt";
            }

            if (normalizedModel == "unet")
            {
                return string.Empty;
            }

            return string.IsNullOrWhiteSpace(weight) ? "yolov5s.pt" : $"{weight}.pt";
        }

    }
}
