using MvcVisionSystem.Yolo;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace MvcVisionSystem._3._Communication.Integration
{
    public sealed class C3DRepeatAssignment
    {
        internal C3DRepeatAssignment(IReadOnlyList<Guid> tokens, IReadOnlyList<C3DTruthRule> rules)
        {
            Tokens = tokens;
            Rules = rules;
        }

        public IReadOnlyList<Guid> Tokens { get; }
        public IReadOnlyList<C3DTruthRule> Rules { get; }
    }

    public sealed class C3DRepeatSample
    {
        private readonly C3DHeightGridInput grid;
        private readonly bool rotated;

        internal C3DRepeatSample(C3DHeightGridInput grid, bool rotated)
        {
            this.grid = grid;
            this.rotated = rotated;
        }

        public int Width => grid.Width;
        public int Height => grid.Height;

        public float GetSample(int row, int column) => grid.GetSample(Map(row, Height), Map(column, Width));
        public bool IsValid(int row, int column) => grid.IsSampleValid(Map(row, Height), Map(column, Width));

        private int Map(int index, int size) => rotated ? size - 1 - index : index;
    }

    public sealed record C3DRepeatAnswer(Guid Token, string PartCode, string PartDisposition,
        string PartReason, string EvidenceSha256, IReadOnlyList<C3DCellReview> Cells);

    public sealed record C3DRepeatRoundFeedback(string JudgmentVersionId, C3DBlindComparison Accuracy,
        int MisclassifiedParts, int FalsePositiveParts, int FalseNegativeParts, int UnknownLocationParts,
        int DeferredParts, int IgnoredParts);

    public sealed record C3DRepeatOperatorFeedback(string ReviewerId, C3DBlindComparison Agreement,
        C3DRepeatRoundFeedback First, C3DRepeatRoundFeedback Second);

    public sealed record C3DRepeatFeedback(string BlindReviewVersionId, string FrozenTestFingerprint, int GoldParts,
        C3DRepeatOperatorFeedback FirstOperator, C3DRepeatOperatorFeedback SecondOperator,
        C3DBlindComparison BetweenOperatorsFirst, C3DBlindComparison BetweenOperatorsSecond);

    /// <summary>Local coordinator. Distribute only one operator's assignment and sample views.
    /// Reviewer identity and separation of filesystem access are the caller's responsibility.</summary>
    public sealed class C3DRepeatReview
    {
        private sealed class Round
        {
            public required C3DBlindReview Review { get; init; }
            public required C3DBlindAssignment Blind { get; init; }
            public required C3DRepeatAssignment Assignment { get; init; }
            public required IReadOnlyDictionary<Guid, C3DTruthSource> Sources { get; init; }
            public Round Previous { get; init; }
            public string VersionId { get; set; }
        }

        private readonly object gate = new();
        private readonly LabelingIntegrationReviewInbox inbox;
        private readonly C3DTruthStandard gold;
        private readonly string blindVersionId;
        private readonly string testFingerprint;
        private readonly Round[] rounds;

        private C3DRepeatReview(LabelingIntegrationReviewInbox inbox, C3DBlindResult baseline, C3DTruthStandard gold,
            string testFingerprint, string firstReviewer, string secondReviewer)
        {
            this.inbox = inbox;
            this.gold = gold;
            this.testFingerprint = testFingerprint;
            blindVersionId = baseline.VersionId;
            var initial = C3DBlindReview.Prepare(inbox, baseline.DatasetVersionId, baseline.CriteriaVersionId, firstReviewer, secondReviewer);
            var repeat = C3DBlindReview.Prepare(inbox, baseline.DatasetVersionId, baseline.CriteriaVersionId, firstReviewer, secondReviewer);
            Round first = CreateRound(initial, initial.First);
            Round second = CreateRound(initial, initial.Second);
            rounds = new[] { first, CreateRound(repeat, repeat.First, first), second, CreateRound(repeat, repeat.Second, second) };
        }

        /// <param name="goldPartCaptureIds">One or more captures identifying the complete parts to score.</param>
        public static C3DRepeatReview Prepare(LabelingIntegrationReviewInbox inbox, string blindVersionId,
            C3DEvaluationPlan frozenTest, string expectedTestFingerprint, IReadOnlyCollection<Guid> goldPartCaptureIds,
            string firstReviewer, string secondReviewer)
        {
            if (frozenTest == null || frozenTest.Split != "test" || !frozenTest.CanEvaluate
                || frozenTest.Fingerprint != expectedTestFingerprint)
                throw new InvalidDataException("Repeat review requires the explicitly pinned eligible test plan.");

            var baseline = C3DBlindReview.Load(inbox, blindVersionId);
            if (baseline.Expert == null)
                throw new InvalidDataException("Repeat review requires an independent expert standard.");
            var reviewers = new[] { baseline.First, baseline.Second, baseline.Final, baseline.Expert }
                .SelectMany(standard => standard.Judgments.Select(judgment => judgment.ExpertId.Trim()))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(firstReviewer) || string.IsNullOrWhiteSpace(secondReviewer)
                || !reviewers.Add(firstReviewer.Trim()) || !reviewers.Add(secondReviewer.Trim()))
                throw new InvalidDataException("Two distinct new reviewers are required.");

            var cases = C3DReviewDatasetVersion.Load(inbox, baseline.DatasetVersionId);
            var test = C3DReviewDatasetVersion.Load(inbox, frozenTest.DatasetVersionId);
            RequireIsolated(inbox, cases, test, frozenTest);
            if (goldPartCaptureIds == null || goldPartCaptureIds.Count == 0)
                throw new InvalidDataException("Select a nonempty subset of gold parts.");
            var expert = baseline.Expert.Judgments.ToDictionary(judgment => judgment.Source.TransactionId);
            var selectedParts = goldPartCaptureIds.Select(id => expert.TryGetValue(id, out var judgment)
                ? Part(judgment) : throw new InvalidDataException("A gold capture is outside the assigned cases.")).ToHashSet();
            var goldJudgments = baseline.Expert.Judgments.Where(judgment => selectedParts.Contains(Part(judgment))).ToArray();
            if (goldJudgments.Length == expert.Count || goldJudgments.GroupBy(Part).Any(part => !part.Any(IsDefinitive)))
                throw new InvalidDataException("Gold must contain explicitly judged parts mixed with non-gold parts.");

            return new C3DRepeatReview(inbox, baseline, baseline.Expert with { Judgments = Array.AsReadOnly(goldJudgments) },
                frozenTest.Fingerprint, firstReviewer.Trim(), secondReviewer.Trim());
        }

        public C3DRepeatAssignment PrepareRound(string reviewerId, int round)
        {
            lock (gate)
            {
                Round state = rounds.FirstOrDefault(item => string.Equals(item.Blind.ReviewerId, reviewerId?.Trim(), StringComparison.OrdinalIgnoreCase)
                    && round == (item.Previous == null ? 1 : 2));
                return RequireActive(state).Assignment;
            }
        }

        public C3DRepeatSample ReadSample(C3DRepeatAssignment assignment, Guid token)
        {
            lock (gate)
            {
                Round state = ActiveRound(assignment);
                if (!state.Sources.TryGetValue(token, out var source))
                    throw new InvalidDataException("Unknown sample token for this assignment.");
                return new C3DRepeatSample(state.Review.ReadSample(source).Grid, state.Previous != null);
            }
        }

        public void Submit(C3DRepeatAssignment assignment, IReadOnlyList<C3DRepeatAnswer> answers)
        {
            lock (gate)
            {
                Round state = ActiveRound(assignment);
                var submitted = answers?.ToArray();
                if (submitted == null || !submitted.Select(answer => answer?.Token).SequenceEqual(assignment.Tokens.Select(token => (Guid?)token)))
                    throw new InvalidDataException("Sample tokens and order must match this assignment.");
                var judgments = submitted.ToDictionary(answer => state.Sources[answer.Token], answer =>
                {
                    var source = state.Sources[answer.Token];
                    var cells = answer.Cells?.Select(cell => Restore(cell, source, state.Previous != null)).ToArray();
                    return new C3DTruthJudgment(source, answer.PartCode, "repeat", state.Blind.ReviewerId,
                        answer.EvidenceSha256, answer.PartDisposition, answer.PartReason, cells);
                });
                state.VersionId = state.Review.Submit(state.Blind, state.Blind.Sources.Select(source => judgments[source]).ToArray());
            }
        }

        public C3DRepeatFeedback OpenFeedback()
        {
            lock (gate)
            {
                if (rounds.Any(round => round.VersionId == null))
                    throw new InvalidDataException("All four rounds must be submitted before feedback.");
                var goldIds = gold.Judgments.Select(judgment => judgment.Source.TransactionId).ToHashSet();
                var standards = rounds.Select(round => C3DTruthStandard.Load(inbox, round.VersionId)).Select(standard => standard with
                {
                    Judgments = Array.AsReadOnly(standard.Judgments.Where(judgment => goldIds.Contains(judgment.Source.TransactionId)).ToArray())
                }).ToArray();
                C3DRepeatOperatorFeedback Operator(int index) => new(rounds[index].Blind.ReviewerId,
                    C3DBlindReview.Compare(standards[index], standards[index + 1]),
                    Accuracy(index), Accuracy(index + 1));
                return new C3DRepeatFeedback(blindVersionId, testFingerprint, gold.Judgments.Select(Part).Distinct().Count(),
                    Operator(0), Operator(2), C3DBlindReview.Compare(standards[0], standards[2]), C3DBlindReview.Compare(standards[1], standards[3]));

                C3DRepeatRoundFeedback Accuracy(int index)
                {
                    // Report the immutable receipt for the full submission, not the gold-only projection.
                    var standard = standards[index];
                    var accuracy = C3DBlindReview.Compare(standard, gold);
                    var parts = standard.Judgments.Zip(gold.Judgments).GroupBy(pair => Part(pair.First));
                    int falsePositive = 0, falseNegative = 0, unknown = 0, deferred = 0, ignored = 0;
                    foreach (var part in parts)
                    {
                        var (actual, expected) = part.FirstOrDefault(pair => IsDefinitive(pair.First) && IsDefinitive(pair.Second));
                        if (expected != null)
                        {
                            if (actual.PartDisposition == "defect" && expected.PartDisposition == "normal") falsePositive++;
                            if (actual.PartDisposition == "normal" && expected.PartDisposition == "defect") falseNegative++;
                        }
                        else if (part.Any(pair => pair.First.PartDisposition == "deferred")) deferred++;
                        else if (part.Any(pair => pair.First.PartDisposition == "ignored")) ignored++;

                        if (part.Any(pair => pair.First.DefectLocation == C3DDefectLocation.Unknown)
                            && !part.Any(pair => pair.First.DefectLocation == C3DDefectLocation.Marked))
                            unknown++;
                    }
                    return new C3DRepeatRoundFeedback(rounds[index].VersionId, accuracy, accuracy.ComparedParts - accuracy.MatchedParts,
                        falsePositive, falseNegative, unknown, deferred, ignored);
                }
            }
        }

        private static void RequireIsolated(LabelingIntegrationReviewInbox inbox, C3DReviewDatasetVersion cases,
            C3DReviewDatasetVersion test, C3DEvaluationPlan frozenTest)
        {
            if (cases.Entries.Any(entry => entry.Sample.Split is not ("train" or "valid")))
                throw new InvalidDataException("Repeat cases cannot include test or unassigned captures.");
            if (cases.Recipe != test.Recipe || cases.LabelBookSha256 != test.LabelBookSha256)
                throw new InvalidDataException("Repeat cases and the frozen plan require the same recipe and Label Book.");
            var testSources = frozenTest.Judgments.Select(judgment => judgment.Source).ToDictionary(source => source.TransactionId);
            if (!testSources.Keys.ToHashSet().SetEquals(test.Entries.Where(entry => entry.Sample.Split == "test").Select(entry => entry.TransactionId)))
                throw new InvalidDataException("The frozen test membership differs from the local dataset.");

            var book = IndustrialLabelBookService.LoadPinned(IndustrialLabelBookService.GetRecipeDirectory(cases.Recipe), cases.LabelBookSha256);
            var caseNodes = cases.Entries.Select(entry => C3DFailureReview.Lineage(inbox, cases.Recipe, book, entry)).ToHashSet();
            var testNodes = test.Entries.Select(entry => C3DFailureReview.Lineage(inbox, test.Recipe, book, entry,
                entry.Sample.Split == "test" ? testSources[entry.TransactionId] : null)).ToArray();
            var heldOut = testNodes.Where((node, index) => test.Entries[index].Sample.Split == "test").ToHashSet();
            var nodes = caseNodes.Concat(testNodes).ToArray();
            if (YoloDatasetSplitService.BuildConnectedGroups(nodes, null).Any(group => group.Any(caseNodes.Contains) && group.Any(heldOut.Contains)))
                throw new InvalidDataException("Repeat cases are connected to the frozen test split.");
        }

        private static Round CreateRound(C3DBlindReview review, C3DBlindAssignment blind, Round previous = null)
        {
            var order = blind.Sources;
            if (previous != null)
            {
                var prior = previous.Assignment.Tokens.Select(token => previous.Sources[token]).ToArray();
                int offset = RandomNumberGenerator.GetInt32(1, prior.Length);
                order = prior.Skip(offset).Concat(prior.Take(offset)).ToArray();
            }
            var tokens = order.Select(_ => Guid.NewGuid()).ToArray();
            return new Round
            {
                Review = review,
                Blind = blind,
                Assignment = new C3DRepeatAssignment(Array.AsReadOnly(tokens), blind.Rules),
                Sources = tokens.Zip(order).ToDictionary(pair => pair.First, pair => pair.Second),
                Previous = previous
            };
        }

        private Round ActiveRound(C3DRepeatAssignment assignment) =>
            RequireActive(rounds.FirstOrDefault(round => ReferenceEquals(round.Assignment, assignment)));

        private static Round RequireActive(Round round)
        {
            if (round == null || round.VersionId != null || (round.Previous != null && round.Previous.VersionId == null))
                throw new InvalidDataException("Unknown or completed assignment, or the previous round is still open.");
            return round;
        }

        private static C3DCellReview Restore(C3DCellReview cell, C3DTruthSource source, bool rotated)
        {
            if (cell.Row < 0 || cell.Row >= source.Height || cell.Column < 0 || cell.Column >= source.Width)
                throw new InvalidDataException("A cell is outside the assigned grid.");
            return rotated ? cell with { Row = source.Height - 1 - cell.Row, Column = source.Width - 1 - cell.Column } : cell;
        }

        private static bool IsDefinitive(C3DTruthJudgment judgment) => judgment.PartDisposition is "normal" or "defect";

        private static (string Lot, string Specimen, string PartId) Part(C3DTruthJudgment judgment) =>
            (judgment.Source.LotId, judgment.Source.SpecimenId, judgment.Source.PartId);
    }
}
