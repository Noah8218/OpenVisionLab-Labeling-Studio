using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Size = System.Drawing.Size;

namespace MvcVisionSystem._1._Core
{
    public enum OcrReadState
    {
        Readable = 1,
        Unreadable = 2
    }

    /// <summary>A text region in source-image coordinates with an explicit reading decision.</summary>
    public sealed record OcrAnnotation
    {
        private const int SchemaVersion = 1;

        private OcrAnnotation(OrientedBoxAnnotation region, Size imageSize, OcrReadState readState, string rawTranscription)
        {
            Region = region;
            ImageSize = imageSize;
            ReadState = readState;
            RawTranscription = rawTranscription;
            NormalizedTranscription = rawTranscription?.Normalize(NormalizationForm.FormC);
        }

        public OrientedBoxAnnotation Region { get; }
        public string RegionId => Region.Id;
        public Size ImageSize { get; }
        public OcrReadState ReadState { get; }
        public string RawTranscription { get; }
        public string NormalizedTranscription { get; }

        public static OcrAnnotation Create(OrientedBoxAnnotation region, Size imageSize, OcrReadState readState, string rawTranscription)
        {
            ArgumentNullException.ThrowIfNull(region);
            ValidateUnicode(region.Id, nameof(region));
            // The box might have been created against a different frame.
            region = region.MoveTo(region.Center, imageSize);
            switch (readState)
            {
                case OcrReadState.Readable:
                    ArgumentException.ThrowIfNullOrWhiteSpace(rawTranscription);
                    ValidateUnicode(rawTranscription, nameof(rawTranscription));
                    break;
                case OcrReadState.Unreadable:
                    if (rawTranscription != null)
                        throw new ArgumentException("An unreadable region must have a null transcription.", nameof(rawTranscription));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(readState));
            }

            return new OcrAnnotation(region, imageSize, readState, rawTranscription);
        }

        public OcrAnnotation EditTranscription(OcrReadState readState, string rawTranscription)
            => Create(Region, ImageSize, readState, rawTranscription);

        public OcrAnnotation EditRegion(OrientedBoxAnnotation region)
        {
            ArgumentNullException.ThrowIfNull(region);
            if (!string.Equals(region.Id, RegionId, StringComparison.Ordinal))
                throw new ArgumentException("An OCR region edit must preserve its ID.", nameof(region));

            return Create(region, ImageSize, ReadState, RawTranscription);
        }

        public string ToJson()
        {
            using JsonDocument region = JsonDocument.Parse(Region.ToJson());
            return JsonSerializer.Serialize(new Document(
                SchemaVersion, ImageSize.Width, ImageSize.Height, region.RootElement, ReadState, RawTranscription));
        }

        public static OcrAnnotation FromJson(string json)
        {
            var document = JsonSerializer.Deserialize<Document>(json) ?? throw new JsonException("An OCR annotation document is required.");
            if (document.Version != SchemaVersion)
                throw new NotSupportedException($"OCR annotation schema version {document.Version} is unsupported.");

            var imageSize = new Size(document.ImageWidth, document.ImageHeight);
            OrientedBoxAnnotation region = OrientedBoxAnnotation.FromJson(document.Region.GetRawText(), imageSize);
            return Create(region, imageSize, document.ReadState, document.RawTranscription);
        }

        private static void ValidateUnicode(string text, string parameterName)
        {
            ReadOnlySpan<char> remaining = text.AsSpan();
            while (!remaining.IsEmpty)
            {
                if (Rune.DecodeFromUtf16(remaining, out _, out int consumed) != OperationStatus.Done)
                    throw new ArgumentException("OCR text must contain valid Unicode scalar values.", parameterName);

                remaining = remaining[consumed..];
            }
        }

        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        private sealed record Document(
            [property: JsonRequired] int Version,
            [property: JsonRequired] int ImageWidth,
            [property: JsonRequired] int ImageHeight,
            [property: JsonRequired] JsonElement Region,
            [property: JsonRequired] OcrReadState ReadState,
            [property: JsonRequired] string RawTranscription);
    }

    public sealed class OcrEvaluationResult
    {
        internal OcrEvaluationResult(int readableReferences, int unreadableReferences, int deferredPredictions,
            int rawExactMatches, int normalizedExactMatches, long referenceCharacters, long characterEdits)
        {
            ReadableReferences = readableReferences;
            UnreadableReferences = unreadableReferences;
            DeferredPredictions = deferredPredictions;
            RawExactMatches = rawExactMatches;
            NormalizedExactMatches = normalizedExactMatches;
            ReferenceCharacters = referenceCharacters;
            CharacterEdits = characterEdits;
        }

        public int ReadableReferences { get; }
        public int UnreadableReferences { get; }
        public int DeferredPredictions { get; }
        public int RawExactMatches { get; }
        public int NormalizedExactMatches { get; }
        public long ReferenceCharacters { get; }
        public long CharacterEdits { get; }
        public double? RawExactMatchRate => Rate(RawExactMatches, ReadableReferences);
        public double? NormalizedExactMatchRate => Rate(NormalizedExactMatches, ReadableReferences);
        public double? CharacterErrorRate => Rate(CharacterEdits, ReferenceCharacters);

        /// <summary>The fraction of all paired regions whose prediction was unreadable.</summary>
        public double? DeferralRate => Rate(DeferredPredictions, ReadableReferences + UnreadableReferences);

        private static double? Rate(long count, long denominator)
            => denominator == 0 ? null : (double)count / denominator;
    }

    public static class OcrEvaluation
    {
        /// <summary>Pairs readings of identical regions by ID. Unreadable references count toward deferral only.</summary>
        public static OcrEvaluationResult Compare(IEnumerable<OcrAnnotation> references, IEnumerable<OcrAnnotation> predictions)
        {
            var referenceById = IndexRegions(references, nameof(references));
            var unmatchedPredictions = IndexRegions(predictions, nameof(predictions));
            int readableReferences = 0;
            int deferredPredictions = 0;
            int rawExactMatches = 0;
            int normalizedExactMatches = 0;
            long referenceCharacters = 0;
            long characterEdits = 0;
            foreach (OcrAnnotation reference in referenceById.Values)
            {
                if (!unmatchedPredictions.Remove(reference.RegionId, out OcrAnnotation prediction))
                    throw new ArgumentException($"Missing prediction for OCR region '{reference.RegionId}'.", nameof(predictions));
                if (reference.ImageSize != prediction.ImageSize || reference.Region != prediction.Region)
                    throw new ArgumentException($"The prediction for OCR region '{reference.RegionId}' must use the same frame, class and geometry.", nameof(predictions));

                if (prediction.ReadState == OcrReadState.Unreadable)
                    deferredPredictions++;
                if (reference.ReadState == OcrReadState.Unreadable)
                    continue;

                readableReferences++;
                Rune[] referenceRunes = reference.NormalizedTranscription.EnumerateRunes().ToArray();
                referenceCharacters += referenceRunes.Length;
                if (prediction.ReadState == OcrReadState.Unreadable)
                {
                    characterEdits += referenceRunes.Length;
                    continue;
                }

                if (string.Equals(reference.RawTranscription, prediction.RawTranscription, StringComparison.Ordinal))
                    rawExactMatches++;
                if (string.Equals(reference.NormalizedTranscription, prediction.NormalizedTranscription, StringComparison.Ordinal))
                    normalizedExactMatches++;
                else
                    characterEdits += EditDistance(referenceRunes, prediction.NormalizedTranscription.EnumerateRunes().ToArray());
            }

            if (unmatchedPredictions.Count != 0)
                throw new ArgumentException("Predictions include OCR region IDs absent from the references.", nameof(predictions));

            return new OcrEvaluationResult(readableReferences, referenceById.Count - readableReferences, deferredPredictions,
                rawExactMatches, normalizedExactMatches, referenceCharacters, characterEdits);
        }

        private static Dictionary<string, OcrAnnotation> IndexRegions(IEnumerable<OcrAnnotation> annotations, string parameterName)
        {
            ArgumentNullException.ThrowIfNull(annotations, parameterName);
            var byId = new Dictionary<string, OcrAnnotation>(StringComparer.Ordinal);
            foreach (OcrAnnotation annotation in annotations)
            {
                if (annotation == null)
                    throw new ArgumentException("OCR region entries must be present.", parameterName);
                if (!byId.TryAdd(annotation.RegionId, annotation))
                    throw new ArgumentException($"Duplicate OCR region ID '{annotation.RegionId}'.", parameterName);
            }

            return byId;
        }

        private static int EditDistance(Rune[] first, Rune[] second)
        {
            if (second.Length > first.Length)
                (first, second) = (second, first);

            var previous = new int[second.Length + 1];
            var current = new int[previous.Length];
            for (int column = 0; column < previous.Length; column++)
                previous[column] = column;

            for (int row = 0; row < first.Length; row++)
            {
                current[0] = row + 1;
                for (int column = 0; column < second.Length; column++)
                {
                    int substitution = previous[column] + (first[row] == second[column] ? 0 : 1);
                    int insertionOrDeletion = 1 + Math.Min(current[column], previous[column + 1]);
                    current[column + 1] = Math.Min(substitution, insertionOrDeletion);
                }

                (previous, current) = (current, previous);
            }

            return previous[second.Length];
        }
    }
}
