using System;
using System.Collections.Generic;

namespace MvcVisionSystem.Yolo
{
    // Adapter capabilities describe supported operations, not the readiness of the installed worker.
    public sealed record ModelAdapterTaskSpec(
        LabelingDatasetPurpose Purpose,
        string Task,
        string Input,
        string Output,
        string WeightsFormat,
        bool CanTrain,
        bool CanInfer,
        bool CanCompare);

    public sealed class ModelAdapterCatalogItem
    {
        public string AdapterKey { get; init; } = string.Empty;

        public string ModelEngine { get; init; } = string.Empty;

        public IReadOnlyList<ModelAdapterTaskSpec> Tasks { get; init; } = Array.Empty<ModelAdapterTaskSpec>();

        public string DisplayName { get; init; } = string.Empty;

        public string AvailabilityText { get; init; } = string.Empty;

        public string TaskContractText { get; init; } = string.Empty;

        public string DataContractText { get; init; } = string.Empty;

        public string RuntimeContractText { get; init; } = string.Empty;

        public string EvidenceContractText { get; init; } = string.Empty;

        public string NextActionText { get; init; } = string.Empty;
    }
}
