using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using MvcVisionSystem._1._Core;

namespace MvcVisionSystem
{
    public enum WpfSmartMaskPointKind
    {
        Positive,
        Negative
    }

    public enum WpfSmartMaskPointInputMode
    {
        None,
        Positive,
        Negative
    }

    public enum WpfSmartMaskPolygonDetail
    {
        Fast,
        Balanced,
        Detailed
    }

    public enum WpfSmartMaskCandidateVersion
    {
        Initial,
        Latest,
        Intermediate
    }

    public sealed class WpfSmartMaskPromptPoint
    {
        public Point Position { get; init; }
        public WpfSmartMaskPointKind Kind { get; init; }
        public int Label => Kind == WpfSmartMaskPointKind.Positive ? 1 : 0;
    }

    public sealed class WpfSmartMaskPromptSnapshot
    {
        public long Generation { get; init; }
        public string ImagePath { get; init; } = string.Empty;
        public string RecipeName { get; init; } = string.Empty;
        public Rectangle PromptBounds { get; init; }
        public int? ClassId { get; init; }
        public string ClassName { get; init; } = string.Empty;
        public WpfSmartMaskPolygonDetail PolygonDetail { get; init; }
        public IReadOnlyList<WpfSmartMaskPromptPoint> Points { get; init; } = Array.Empty<WpfSmartMaskPromptPoint>();
    }

    /// <summary>
    /// Owns one operator-driven Smart Mask instance, including its prompt and
    /// session-only correction history. Candidate review and
    /// canonical annotation persistence remain with their existing owners.
    /// </summary>
    public class SmartMaskPromptSessionService
    {
        private sealed record Variant(YoloWorkerSmokeCandidate Saved, BitArray LocalBaseline, Size LocalSize)
        {
            internal BitArray Edited { get; set; }
            internal Size EditedSize { get; set; }
        }

        private sealed record Correction(WpfSmartMaskPromptSnapshot Prompt, Variant Standard, Variant Alternative,
            MaskCandidateEditBufferService.ManualEdits InheritedEdits)
        {
            internal bool UseAlternative { get; set; }
            internal Variant Selected => UseAlternative ? Alternative : Standard;
        }

        private readonly List<WpfSmartMaskPromptPoint> points = new List<WpfSmartMaskPromptPoint>();
        private readonly List<Correction> corrections = new();
        private long generation;
        private YoloWorkerSmokeCandidate initialCandidate;
        private YoloWorkerSmokeCandidate latestCandidate;
        private YoloWorkerSmokeCandidate selectedCandidate;

        internal event Action SessionReset;

        public bool HasSession { get; private set; }
        public string ImagePath { get; private set; } = string.Empty;
        public string RecipeName { get; private set; } = string.Empty;
        public Rectangle PromptBounds { get; private set; }
        public int? ClassId { get; private set; }
        public string ClassName { get; private set; } = string.Empty;
        public WpfSmartMaskPointInputMode InputMode { get; private set; }
        public WpfSmartMaskPolygonDetail PolygonDetail { get; private set; } = WpfSmartMaskPolygonDetail.Balanced;
        public bool HasProducedCandidate { get; private set; }
        internal int CorrectionCount => corrections.Count;
        internal int CorrectionIndex { get; private set; } = -1;

        internal bool HasCorrectionPair => CorrectionIndex >= 0 && corrections[CorrectionIndex].Alternative != null;
        internal bool IsAlternativeSelected => HasCorrectionPair && corrections[CorrectionIndex].UseAlternative;
        internal bool HasInheritedEdits => CorrectionIndex >= 0 && corrections[CorrectionIndex].InheritedEdits != null;
        internal bool HasLocalCorrection => CorrectionIndex >= 0 && corrections[CorrectionIndex].Selected.LocalBaseline != null;
        internal bool UseLocalCorrection { get; private set; }
        internal bool IsCorrectionAtCurrentPoints => CorrectionIndex >= 0 && MatchesPointPrefix(corrections[CorrectionIndex], points.Count);

        internal void SetLocalCorrection(bool local) => UseLocalCorrection = local;

        internal WpfSmartMaskPromptPoint GetLocalCorrectionPoint()
            => UseLocalCorrection && CorrectionIndex >= 0 && points.Count > 0
                && MatchesPointPrefix(corrections[CorrectionIndex], points.Count - 1) ? points[^1] : null;

        internal bool TryUndoLocalCorrectionPoint(WpfSmartMaskPromptPoint point)
            => point != null && ReferenceEquals(point, GetLocalCorrectionPoint()) && RemoveLastPoint();

        private bool MatchesPoints(Correction step, int count)
            => step.Prompt.PolygonDetail == PolygonDetail && MatchesPointPrefix(step, count);

        // Reference identity distinguishes branches even if the same location is clicked twice.
        private bool MatchesPointPrefix(Correction step, int count)
        {
            if (step.Prompt.Points.Count != count) return false;
            for (int i = 0; i < count; i++)
                if (!ReferenceEquals(step.Prompt.Points[i], points[i])) return false;
            return true;
        }

        internal bool CanSwitchVariant => HasCorrectionPair && MatchesPoints(corrections[CorrectionIndex], points.Count);

        internal int PreviousPointStep()
        {
            if (CorrectionIndex < 0 || points.Count == 0) return -1;
            for (int i = CorrectionIndex; i >= 0; i--)
            {
                Correction step = corrections[i];
                if (UseLocalCorrection && MatchesPointPrefix(step, points.Count - 1)) return i;
                if ((HasCorrectionPair || HasInheritedEdits || HasLocalCorrection || step.Alternative != null
                    || step.InheritedEdits != null || step.Selected.LocalBaseline != null)
                    && MatchesPoints(step, points.Count - 1)) return i;
            }
            return -1;
        }

        internal void SaveCurrentEdit(MaskCandidateEditBufferService buffer)
        {
            if (CorrectionIndex >= 0 && buffer.HasSession)
                SaveCurrentEdit(buffer.ImageSize, buffer.PackEdit());
        }

        internal void SaveCurrentEdit(Size size, BitArray edit)
        {
            if (CorrectionIndex < 0) return;
            Variant selected = corrections[CorrectionIndex].Selected;
            selected.EditedSize = size;
            selected.Edited = edit;
        }

        internal YoloWorkerSmokeCandidate PreviousCorrection =>
            CorrectionIndex > 0 ? corrections[CorrectionIndex - 1].Selected.Saved : null;

        internal bool TryGetSavedEdit(int index, bool? alternative, Size size, out BitArray edit)
        {
            var step = corrections[index];
            Variant selected = (alternative ?? step.UseAlternative) ? step.Alternative : step.Standard;
            edit = selected.Edited;
            return edit == null || selected.EditedSize == size;
        }

        internal bool TryGetLocalBaseline(int index, bool? alternative, Size size, out BitArray localBaseline)
        {
            var step = corrections[index];
            Variant selected = (alternative ?? step.UseAlternative) ? step.Alternative : step.Standard;
            localBaseline = selected.LocalBaseline;
            return localBaseline == null || selected.LocalSize == size;
        }

        internal MaskCandidateEditBufferService.ManualEdits InheritedEditsAt(int index)
            => corrections[index].InheritedEdits;

        internal bool ApplySavedEdit(int index, byte[] mask, Size size)
        {
            var inherited = InheritedEditsAt(index);
            if (inherited != null && inherited.Size != size) return false;
            if (!TryGetSavedEdit(index, null, size, out BitArray edited)
                || !TryGetLocalBaseline(index, null, size, out BitArray localBaseline))
                return false;
            if (edited != null)
            {
                if (edited.Length != mask.Length) return false;
                MaskCandidateEditBufferService.CopyPackedPixels(edited, mask);
                return true;
            }
            if (localBaseline != null)
            {
                if (localBaseline.Length != mask.Length) return false;
                MaskCandidateEditBufferService.CopyPackedPixels(localBaseline, mask);
            }
            inherited?.Apply(mask);
            return true;
        }
        public bool HasCandidateComparison
            => initialCandidate != null
                && latestCandidate != null
                && !ReferenceEquals(initialCandidate, latestCandidate);
        public WpfSmartMaskCandidateVersion SelectedCandidateVersion { get; private set; }
        public IReadOnlyList<WpfSmartMaskPromptPoint> Points => points;
        public int PositivePointCount => points.FindAll(point => point.Kind == WpfSmartMaskPointKind.Positive).Count;
        public int NegativePointCount => points.FindAll(point => point.Kind == WpfSmartMaskPointKind.Negative).Count;
        public int MaximumPolygonPoints => PolygonDetail switch
        {
            WpfSmartMaskPolygonDetail.Fast => 48,
            WpfSmartMaskPolygonDetail.Detailed => 256,
            _ => 96
        };

        public WpfSmartMaskPromptSnapshot Start(
            string imagePath,
            string recipeName,
            Rectangle promptBounds,
            int? classId,
            string className)
        {
            MarkCandidateResolved();
            HasSession = true;
            ImagePath = imagePath ?? string.Empty;
            RecipeName = recipeName ?? string.Empty;
            PromptBounds = promptBounds;
            ClassId = classId;
            ClassName = string.IsNullOrWhiteSpace(className) ? "Defect" : className.Trim();
            // The reference workflow accepts a normal click as an include point
            // immediately after the AI prompt opens.  Keep the explicit mode
            // buttons available, but make the safe/default path useful without
            // an extra mode-selection click.
            InputMode = WpfSmartMaskPointInputMode.Positive;
            HasProducedCandidate = false;
            points.Clear();
            return Capture();
        }

        public void Reset()
        {
            MarkCandidateResolved();
            HasSession = false;
            SessionReset?.Invoke();
            ImagePath = string.Empty;
            RecipeName = string.Empty;
            PromptBounds = Rectangle.Empty;
            ClassId = null;
            ClassName = string.Empty;
            InputMode = WpfSmartMaskPointInputMode.None;
            HasProducedCandidate = false;
            points.Clear();
        }

        public void InvalidatePendingGeneration()
        {
            if (HasSession)
            {
                generation++;
            }
        }

        public void SetInputMode(WpfSmartMaskPointInputMode mode)
            => InputMode = HasSession ? mode : WpfSmartMaskPointInputMode.None;

        public void SetPolygonDetail(WpfSmartMaskPolygonDetail detail)
        {
            if (PolygonDetail == detail)
            {
                return;
            }

            PolygonDetail = detail;
            generation++;
        }

        public bool RecordCandidate(YoloWorkerSmokeCandidate candidate)
            => RecordCandidate(candidate, null);

        internal bool RecordCandidate(YoloWorkerSmokeCandidate candidate, YoloWorkerSmokeCandidate alternative,
            MaskCandidateEditBufferService.ManualEdits inheritedEdits = null,
            byte[] localBaseline = null, byte[] alternativeLocalBaseline = null, Size localSize = default)
        {
            if (!HasSession || candidate == null)
            {
                return false;
            }

            // Commit a branch only after a valid replacement has arrived.
            if (CorrectionIndex >= 0 && CorrectionIndex + 1 < corrections.Count
                && (alternative != null || inheritedEdits != null || localBaseline != null || HasCorrectionPair || HasInheritedEdits || HasLocalCorrection
                    || corrections[CorrectionIndex + 1].Alternative != null || corrections[CorrectionIndex + 1].InheritedEdits != null
                    || corrections[CorrectionIndex + 1].Selected.LocalBaseline != null))
                corrections.RemoveRange(CorrectionIndex + 1, corrections.Count - CorrectionIndex - 1);

            // Store generated contours and pack rasters only for steps that also have local changes.
            if (corrections.Count == MaskCandidateEditBufferService.MaxHistoryEntries)
            {
                corrections.RemoveAt(1);
            }

            var standard = new Variant(AnnotationHistoryService.CloneCandidate(candidate), MaskCandidateEditBufferService.PackPixels(localBaseline), localSize);
            var alternate = alternative == null ? null : new Variant(AnnotationHistoryService.CloneCandidate(alternative),
                MaskCandidateEditBufferService.PackPixels(alternativeLocalBaseline), localSize);
            corrections.Add(new Correction(Capture(), standard, alternate, inheritedEdits));
            CorrectionIndex = corrections.Count - 1;
            initialCandidate ??= candidate;
            latestCandidate = candidate;
            selectedCandidate = candidate;
            SelectedCandidateVersion = WpfSmartMaskCandidateVersion.Latest;
            HasProducedCandidate = true;
            return true;
        }

        public bool TrySelectCandidate(
            WpfSmartMaskCandidateVersion version,
            out YoloWorkerSmokeCandidate candidate)
            => TrySelectCandidate(version, out candidate, null);

        internal bool TrySelectCandidate(
            WpfSmartMaskCandidateVersion version,
            out YoloWorkerSmokeCandidate candidate,
            Func<YoloWorkerSmokeCandidate, bool> preparePreview)
        {
            candidate = version == WpfSmartMaskCandidateVersion.Initial
                ? initialCandidate
                : latestCandidate;
            if (!HasSession || !HasCandidateComparison || candidate == null
                || version is not (WpfSmartMaskCandidateVersion.Initial or WpfSmartMaskCandidateVersion.Latest)
                || preparePreview?.Invoke(candidate) == false)
            {
                candidate = null;
                return false;
            }

            RestorePrompt(version == WpfSmartMaskCandidateVersion.Initial ? 0 : corrections.Count - 1, candidate);
            return true;
        }

        internal bool TrySelectCorrection(
            int index,
            out YoloWorkerSmokeCandidate candidate,
            Func<YoloWorkerSmokeCandidate, bool> preparePreview = null)
        {
            candidate = null;
            if (!HasSession || index < 0 || index >= corrections.Count)
            {
                return false;
            }

            var saved = AnnotationHistoryService.CloneCandidate(corrections[index].Selected.Saved);
            if (preparePreview?.Invoke(saved) == false)
            {
                return false;
            }

            candidate = saved;
            RestorePrompt(index, candidate);
            return true;
        }

        internal bool TrySwitchVariant(bool alternative, out YoloWorkerSmokeCandidate candidate,
            Func<YoloWorkerSmokeCandidate, bool> preparePreview)
        {
            candidate = null;
            if (!CanSwitchVariant || alternative == IsAlternativeSelected) return false;

            var step = corrections[CorrectionIndex];
            var selected = alternative ? step.Alternative : step.Standard;
            var copy = AnnotationHistoryService.CloneCandidate(selected.Saved);
            if (!preparePreview(copy)) return false;

            step.UseAlternative = alternative;
            RestorePrompt(CorrectionIndex, copy);
            candidate = copy;
            return true;
        }

        private void RestorePrompt(int index, YoloWorkerSmokeCandidate candidate)
        {
            CorrectionIndex = index;
            WpfSmartMaskPromptSnapshot prompt = corrections[index].Prompt;
            generation++;
            points.Clear();
            points.AddRange(prompt.Points);
            PolygonDetail = prompt.PolygonDetail;
            SelectedCandidateVersion = index == corrections.Count - 1 ? WpfSmartMaskCandidateVersion.Latest
                : index == 0 ? WpfSmartMaskCandidateVersion.Initial : WpfSmartMaskCandidateVersion.Intermediate;
            RestoreSelectedCandidateReference(candidate);
        }

        public bool IsSelectedCandidate(YoloWorkerSmokeCandidate candidate)
            => candidate != null && ReferenceEquals(selectedCandidate, candidate);

        public bool RestoreSelectedCandidateReference(YoloWorkerSmokeCandidate candidate)
        {
            if (!HasSession || !HasProducedCandidate || candidate == null)
            {
                return false;
            }

            if (CorrectionIndex >= 0)
            {
                Correction step = corrections[CorrectionIndex];
                if ((step.InheritedEdits != null || step.Selected.Edited != null || step.Selected.LocalBaseline != null)
                    && !MatchesEditedCandidate(step.Selected.Saved, candidate))
                    return false;
            }

            selectedCandidate = candidate;
            if (SelectedCandidateVersion == WpfSmartMaskCandidateVersion.Initial)
            {
                initialCandidate = candidate;
            }
            else if (SelectedCandidateVersion == WpfSmartMaskCandidateVersion.Latest)
            {
                latestCandidate = candidate;
            }

            return true;
        }

        private static bool MatchesEditedCandidate(YoloWorkerSmokeCandidate saved, YoloWorkerSmokeCandidate candidate)
            => saved.Index == candidate.Index && saved.ClassId == candidate.ClassId
                && string.Equals(saved.ClassName, candidate.ClassName, StringComparison.Ordinal)
                && EqualPolygon(saved.PolygonPoints, candidate.PolygonPoints)
                && EqualPolygon(saved.NormalizedPolygonPoints, candidate.NormalizedPolygonPoints);

        private static bool EqualPolygon(
            IReadOnlyList<MvcVisionSystem._3._Communication.TCP.DetectionPolygonPoint> first,
            IReadOnlyList<MvcVisionSystem._3._Communication.TCP.DetectionPolygonPoint> second)
        {
            if (ReferenceEquals(first, second)) return true;
            if (first == null || second == null || first.Count != second.Count) return false;
            for (int i = 0; i < first.Count; i++)
            {
                if (first[i]?.X != second[i]?.X || first[i]?.Y != second[i]?.Y) return false;
            }
            return true;
        }

        public void MarkCandidateResolved()
        {
            generation++;
            UseLocalCorrection = false;
            corrections.Clear();
            CorrectionIndex = -1;
            selectedCandidate = null;
            initialCandidate = null;
            latestCandidate = null;
            SelectedCandidateVersion = WpfSmartMaskCandidateVersion.Latest;
        }

        public bool MatchesContext(string currentImagePath, string currentRecipeName)
            => HasSession
                && string.Equals(ImagePath, currentImagePath ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                && string.Equals(RecipeName, currentRecipeName ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        public bool TryAddPoint(Point point, Size imageSize)
        {
            if (!HasSession
                || InputMode == WpfSmartMaskPointInputMode.None
                || imageSize.IsEmpty
                || point.X < 0
                || point.Y < 0
                || point.X >= imageSize.Width
                || point.Y >= imageSize.Height)
            {
                return false;
            }

            points.Add(new WpfSmartMaskPromptPoint
            {
                Position = point,
                Kind = InputMode == WpfSmartMaskPointInputMode.Positive
                    ? WpfSmartMaskPointKind.Positive
                    : WpfSmartMaskPointKind.Negative
            });
            generation++;
            return true;
        }

        public bool UndoPoint()
        {
            if (!RemoveLastPoint()) return false;
            UpdateLocalPointBaseline();
            return true;
        }

        private bool RemoveLastPoint()
        {
            if (points.Count == 0)
            {
                return false;
            }

            points.RemoveAt(points.Count - 1);
            generation++;
            return true;
        }

        public bool ClearPoints()
        {
            if (points.Count == 0)
            {
                return false;
            }

            points.Clear();
            generation++;
            UpdateLocalPointBaseline();
            return true;
        }

        private void UpdateLocalPointBaseline()
        {
            if (UseLocalCorrection && CorrectionIndex >= 0)
                corrections[CorrectionIndex] = corrections[CorrectionIndex] with { Prompt = Capture() };
        }

        public bool Matches(WpfSmartMaskPromptSnapshot snapshot, string currentImagePath, string currentRecipeName)
            => snapshot != null
                && HasSession
                && generation == snapshot.Generation
                && string.Equals(ImagePath, currentImagePath ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                && string.Equals(RecipeName, currentRecipeName ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        public WpfSmartMaskPromptSnapshot Capture()
            => new WpfSmartMaskPromptSnapshot
            {
                Generation = generation,
                ImagePath = ImagePath,
                RecipeName = RecipeName,
                PromptBounds = PromptBounds,
                ClassId = ClassId,
                ClassName = ClassName,
                PolygonDetail = PolygonDetail,
                Points = points.ToArray()
            };
    }

    [Obsolete("Use SmartMaskPromptSessionService.", false)]
    public sealed class WpfSmartMaskPromptSessionService : SmartMaskPromptSessionService
    {
    }
}
