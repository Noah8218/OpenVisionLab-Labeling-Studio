using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace MvcVisionSystem._3._Communication.Integration
{
    /// <summary>Export evidence only. Source identity, coordinates and the original predictions stay with the local evaluator.</summary>
    public static class C3DCaseExport
    {
        public static byte[] Export(C3DEvaluationPlan test, C3DOperatingPoint leftPoint, C3DScoredRun left,
            C3DOperatingPoint rightPoint, C3DScoredRun right) =>
            Build(test, leftPoint, left, rightPoint, right).Bytes;

        /// <summary>Use a freshly prepared local plan and retained predictions. A byte comparison does not authenticate the producer.</summary>
        public static (C3DTruthJudgment Judgment, int Row, int Column, string DefectCode, string ModelSha256) ReplayMiss(
            ReadOnlySpan<byte> report, int captureNumber, int eventNumber, string modelSha256, C3DEvaluationPlan test,
            C3DOperatingPoint leftPoint, C3DScoredRun left, C3DOperatingPoint rightPoint, C3DScoredRun right)
        {
            var replay = Build(test, leftPoint, left, rightPoint, right);
            if (!report.SequenceEqual(replay.Bytes))
                throw new InvalidDataException("The report differs from the retained evaluation inputs.");
            if (captureNumber < 1 || captureNumber > test.Judgments.Count)
                throw new InvalidDataException("Unknown capture number.");
            var side = string.Equals(modelSha256, left.ModelSha256, StringComparison.OrdinalIgnoreCase) ? replay.Left
                : string.Equals(modelSha256, right.ModelSha256, StringComparison.OrdinalIgnoreCase) ? replay.Right
                : throw new InvalidDataException("Unknown model.");
            var judgment = test.Judgments[captureNumber - 1];
            Guid id = judgment.Source.TransactionId;
            var events = side.Reject[id].Events;
            if (eventNumber < 1 || eventNumber > events.Length || side.Outcome(id, eventNumber - 1) != "miss")
                throw new InvalidDataException("Choose a missed event for this model.");
            var selected = events[eventNumber - 1];
            return (judgment, selected.Row, selected.Column, selected.Code, side.Run.ModelSha256);
        }

        private static (byte[] Bytes, Side Left, Side Right) Build(C3DEvaluationPlan test, C3DOperatingPoint leftPoint,
            C3DScoredRun left, C3DOperatingPoint rightPoint, C3DScoredRun right)
        {
            ArgumentNullException.ThrowIfNull(leftPoint);
            ArgumentNullException.ThrowIfNull(rightPoint);
            if (string.Equals(leftPoint.ModelSha256, rightPoint.ModelSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Comparison requires two different models.");
            var a = new Side(test, leftPoint, left);
            var b = new Side(test, rightPoint, right);
            var codes = test.DefectCodes.Order(StringComparer.Ordinal).Select((code, i) => (code, number: i + 1))
                .ToDictionary(item => item.code, item => item.number, StringComparer.Ordinal);

            // The pinned truth is ordered by transaction. Component order depends only on its eligible truth cells.
            var captures = test.Judgments.Select((judgment, i) =>
            {
                Guid id = judgment.Source.TransactionId;
                return new
                {
                    CaptureNumber = i + 1, judgment.Source.SourceSha256, judgment.EvidenceSha256, judgment.PartDisposition,
                    Left = a.Predictions(id, codes), Right = b.Predictions(id, codes),
                    Events = a.Reject[id].Events.Select((ev, index) => new
                    {
                        EventNumber = index + 1, ClassNumber = codes[ev.Code], ev.AreaCells,
                        Left = a.Outcome(id, index), Right = b.Outcome(id, index)
                    })
                };
            });
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                Schema = "c3d-cases-v1", test.DatasetVersionId, test.TruthVersionId, test.Fingerprint,
                test.EvaluatorCodeSha256, test.EventIouThreshold, Left = a.Summary, Right = b.Summary, Captures = captures
            });
            return (bytes, a, b);
        }

        private sealed class Side
        {
            private readonly Dictionary<Guid, C3DScoredCapture> hold;
            internal readonly Dictionary<Guid, C3DScoredCapture> Reject;
            internal readonly C3DScoredRun Run;
            internal readonly object Summary;

            internal Side(C3DEvaluationPlan test, C3DOperatingPoint point, C3DScoredRun run)
            {
                var result = point.EvaluateTest(test, run);
                Run = run;
                var policy = result.Policy;
                Reject = Observe(policy.RejectConfidence);
                hold = policy.HoldConfidence == policy.RejectConfidence ? Reject : Observe(policy.HoldConfidence);
                Summary = new
                {
                    ModelSha256 = run.ModelSha256.ToLowerInvariant(), run.CaptureConfidenceFloor,
                    ValidationFingerprint = point.Validation.AtReject.EvaluationFingerprint,
                    policy.HoldConfidence, policy.RejectConfidence, policy.MaximumPartFalseAlarmRate, policy.MaximumFalseEventsPerPart,
                    policy.MissCost, policy.FalseAlarmCost, policy.ReinspectionCost,
                    result.MissedParts, result.FalseAlarmParts, result.ReinspectionParts
                };

                Dictionary<Guid, C3DScoredCapture> Observe(double threshold)
                {
                    var predictions = run.Events.ToDictionary(pair => pair.Key, pair => pair.Value
                        .Where(item => item.Confidence >= threshold).Select(item => item.Prediction).ToArray());
                    var captures = new Dictionary<Guid, C3DScoredCapture>();
                    C3DInspectionScore.Evaluate(test, predictions, capture => captures.Add(capture.Truth.Source.TransactionId, capture));
                    return captures;
                }
            }

            internal string Outcome(Guid id, int index) => Reject[id].Events[index].Matched ? "rejectMatch"
                : hold[id].Events[index].Matched ? "holdMatch" : "miss";

            internal object Predictions(Guid id, Dictionary<string, int> codes)
            {
                var capture = Reject[id];
                var raw = Run.Events[id];
                // Bind all masks, including below-threshold predictions, without exporting their cells.
                var masks = raw.Select(item => item.Prediction.Cells.Order().Select(cell => new { cell.Row, cell.Column }));
                return new
                {
                    CaptureDecision = !capture.Included ? "excluded" : capture.Predictions > 0 ? "reject"
                        : hold[id].Predictions > 0 ? "hold" : "accept",
                    FalseEventsAtReject = capture.Predictions - capture.Events.Count(ev => ev.Matched),
                    ExcludedAtReject = capture.ExcludedPredictions,
                    MasksSha256 = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(masks))).ToLowerInvariant(),
                    Predictions = raw.Select(item => new
                    {
                        ClassNumber = codes[item.Prediction.DefectCode], item.Confidence, AreaCells = item.Prediction.Cells.Count
                    })
                };
            }
        }
    }
}
