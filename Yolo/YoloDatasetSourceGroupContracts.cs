using Newtonsoft.Json;
using System;
using System.Collections.Generic;

namespace MvcVisionSystem.Yolo
{
    /// <summary>
    /// Optional dataset-local source lineage metadata. The sidecar is kept
    /// separate from images and annotations so legacy datasets remain valid
    /// when no source-group information was supplied.
    /// </summary>
    public sealed class YoloDatasetSourceGroupSidecar
    {
        [JsonProperty("schemaVersion")]
        public int SchemaVersion { get; set; } = YoloDatasetSourceGroupService.SchemaVersion;

        [JsonProperty("entries")]
        public List<YoloDatasetSourceGroupEntry> Entries { get; set; } = new List<YoloDatasetSourceGroupEntry>();
    }

    public sealed class YoloDatasetSourceGroupEntry
    {
        [JsonProperty("relativeImagePath")]
        public string RelativeImagePath { get; set; } = string.Empty;

        [JsonProperty("sourceId")]
        public string SourceId { get; set; } = string.Empty;

        [JsonProperty("sourceGroupId")]
        public string SourceGroupId { get; set; } = string.Empty;

        [JsonProperty("parentSourceId")]
        public string ParentSourceId { get; set; } = string.Empty;

        [JsonProperty("transformation")]
        public string Transformation { get; set; } = string.Empty;

        [JsonProperty("captureBundleId")]
        public string CaptureBundleId { get; set; } = string.Empty;

        [JsonProperty("lotId")]
        [JsonConverter(typeof(IndustrialIdentityIdConverter))]
        public string LotId { get; set; }

        [JsonProperty("specimenId")]
        [JsonConverter(typeof(IndustrialIdentityIdConverter))]
        public string SpecimenId { get; set; }

        [JsonProperty("partId")]
        [JsonConverter(typeof(IndustrialIdentityIdConverter))]
        public string PartId { get; set; }

        [JsonProperty("captureId")]
        [JsonConverter(typeof(IndustrialIdentityIdConverter))]
        public string CaptureId { get; set; }

        public bool ShouldSerializeLotId() => LotId != null;
        public bool ShouldSerializeSpecimenId() => SpecimenId != null;
        public bool ShouldSerializePartId() => PartId != null;
        public bool ShouldSerializeCaptureId() => CaptureId != null;
    }

    internal sealed class IndustrialIdentityIdConverter : JsonConverter<string>
    {
        public override string ReadJson(JsonReader reader, Type objectType, string existingValue, bool hasExistingValue, JsonSerializer serializer)
        {
            if (hasExistingValue)
                throw new JsonSerializationException($"Industrial identifier '{reader.Path}' must occur only once.");

            if (reader.TokenType != JsonToken.String)
                throw new JsonSerializationException($"Industrial identifier '{reader.Path}' must be a string.");

            return (string)reader.Value;
        }

        public override void WriteJson(JsonWriter writer, string value, JsonSerializer serializer)
            => writer.WriteValue(value.Trim());
    }

    public sealed record YoloDatasetIndustrialIdentity
    {
        internal YoloDatasetIndustrialIdentity(string lotId, string specimenId, string partId, string captureId)
        {
            LotId = lotId;
            SpecimenId = specimenId;
            PartId = partId;
            CaptureId = captureId;
        }

        public string LotId { get; }
        public string SpecimenId { get; }
        public string PartId { get; }
        public string CaptureId { get; }

        // Length prefixes preserve component boundaries even when identifiers contain separators.
        public string PartGroupKey => FormattableString.Invariant($"part:{LotId.Length}:{LotId}{SpecimenId.Length}:{SpecimenId}{PartId.Length}:{PartId}");
    }

    public sealed class YoloDatasetSourceGroupLoadResult
    {
        internal YoloDatasetSourceGroupLoadResult(
            string sidecarPath,
            bool isAvailable,
            bool isValid,
            YoloDatasetSourceGroupSidecar sidecar,
            IReadOnlyList<string> errors)
        {
            SidecarPath = sidecarPath ?? string.Empty;
            IsAvailable = isAvailable;
            IsValid = isValid;
            Sidecar = sidecar ?? new YoloDatasetSourceGroupSidecar();
            Errors = errors ?? Array.Empty<string>();
        }

        public string SidecarPath { get; }

        public bool IsAvailable { get; }

        public bool IsValid { get; }

        public YoloDatasetSourceGroupSidecar Sidecar { get; }

        public IReadOnlyList<string> Errors { get; }

        public IReadOnlyList<YoloDatasetSourceGroupEntry> Entries =>
            Sidecar.Entries ?? (IReadOnlyList<YoloDatasetSourceGroupEntry>)Array.Empty<YoloDatasetSourceGroupEntry>();

        public string Summary => string.Join(Environment.NewLine, Errors);
    }

    public sealed class YoloDatasetSourceGroupResolution
    {
        internal YoloDatasetSourceGroupResolution(
            string relativeImagePath,
            bool isKnown,
            string sourceId,
            string sourceGroupId,
            string originalSourceId,
            string parentSourceId,
            string transformation,
            string captureBundleId,
            IReadOnlyList<string> lineageSourceIds,
            YoloDatasetIndustrialIdentity industrialIdentity)
        {
            RelativeImagePath = relativeImagePath ?? string.Empty;
            IsKnown = isKnown;
            SourceId = sourceId ?? YoloDatasetSourceGroupService.Unknown;
            SourceGroupId = sourceGroupId ?? YoloDatasetSourceGroupService.Unknown;
            OriginalSourceId = originalSourceId ?? YoloDatasetSourceGroupService.Unknown;
            ParentSourceId = parentSourceId ?? YoloDatasetSourceGroupService.Unknown;
            Transformation = transformation ?? YoloDatasetSourceGroupService.Unknown;
            CaptureBundleId = captureBundleId ?? YoloDatasetSourceGroupService.Unknown;
            LineageSourceIds = lineageSourceIds ?? Array.Empty<string>();
            IndustrialIdentity = industrialIdentity;
        }

        public string RelativeImagePath { get; }

        public bool IsKnown { get; }

        public string SourceId { get; }

        public string SourceGroupId { get; }

        public string OriginalSourceId { get; }

        public string ParentSourceId { get; }

        public string Transformation { get; }

        public string CaptureBundleId { get; }

        public IReadOnlyList<string> LineageSourceIds { get; }

        public YoloDatasetIndustrialIdentity IndustrialIdentity { get; }
    }
}
