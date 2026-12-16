using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MvcVisionSystem
{
    public enum C3DCellDisposition
    {
        Unreviewed,
        SensorInvalid,
        Normal,
        Defect,
        Ignored,
        Deferred
    }

    public readonly record struct C3DCellReview(
        int Row, int Column, C3DCellDisposition Disposition, string DefectCode = null, string Reason = null);

    public readonly record struct C3DGridReviewCounts(
        int Normal, int Defect, int Unreviewed, int SensorInvalid, int Ignored, int Deferred)
    {
        public int ExcludedSampleCount => Unreviewed + SensorInvalid + Ignored + Deferred;
        public int TrainingSampleCount => Normal + Defect;
        public int EvaluationSampleCount => Normal + Defect;
        public bool HasUsableTruth => EvaluationSampleCount > 0;
        public bool HasCompleteTruthCoverage => HasUsableTruth && ExcludedSampleCount == 0;
        public bool IsEntireGridExplicitlyNormal => HasCompleteTruthCoverage && Defect == 0;
    }

    /// <summary>Explicit review decisions for one source grid. Unwritten cells derive their disposition from sensor validity.</summary>
    public sealed class C3DGridReview
    {
        private readonly C3DHeightGridInput source;
        private readonly Dictionary<int, C3DCellReview> decisions;

        private C3DGridReview(C3DHeightGridInput source, Dictionary<int, C3DCellReview> decisions,
            C3DGridReviewCounts counts, string labelBookRevisionSha256)
        {
            this.source = source;
            this.decisions = decisions;
            Counts = counts;
            LabelBookRevisionSha256 = labelBookRevisionSha256;
        }

        public string SourceSha256 => source.SourceSha256;
        public int GridWidth => source.Width;
        public int GridHeight => source.Height;
        public string LabelBookRevisionSha256 { get; }
        public C3DGridReviewCounts Counts { get; }

        public static C3DGridReview Create(
            C3DHeightGridInput source, string sourceSha256, int gridWidth, int gridHeight,
            IEnumerable<C3DCellReview> explicitDecisions = null, string recipeName = null, string labelBookRevisionSha256 = null)
        {
            ArgumentNullException.ThrowIfNull(source);
            if (!source.MatchesIdentity(sourceSha256, gridWidth, gridHeight))
            {
                throw new InvalidDataException("Review source SHA-256 and dimensions must match the C3D grid.");
            }

            HashSet<string> activeDefectCodes = null;
            if (recipeName != null || labelBookRevisionSha256 != null)
            {
                if (string.IsNullOrWhiteSpace(recipeName) || string.IsNullOrWhiteSpace(labelBookRevisionSha256))
                {
                    throw new InvalidDataException("A review label book requires a recipe and pinned revision.");
                }
                string directory = IndustrialLabelBookService.GetRecipeDirectory(recipeName);
                IndustrialLabelBookRevision book = IndustrialLabelBookService.LoadPinned(directory, labelBookRevisionSha256);
                labelBookRevisionSha256 = book.RevisionSha256;
                activeDefectCodes = book.Classes.Where(item => item.Kind == "defect" && !item.IsArchived)
                    .Select(item => item.Code).ToHashSet(StringComparer.Ordinal);
            }

            var decisions = new Dictionary<int, C3DCellReview>();
            int normal = 0;
            int defect = 0;
            int ignored = 0;
            int deferred = 0;
            foreach (C3DCellReview decision in explicitDecisions ?? Array.Empty<C3DCellReview>())
            {
                if (decision.Row < 0 || decision.Row >= source.Height || decision.Column < 0 || decision.Column >= source.Width)
                {
                    throw new InvalidDataException("A C3D review cell is outside the source grid.");
                }
                int index = source.GetIndex(decision.Row, decision.Column);
                if (!source.IsValidAtIndex(index))
                {
                    throw new InvalidDataException("A C3D review disposition cannot overwrite a sensor-invalid cell.");
                }
                if (decision.Disposition != C3DCellDisposition.Defect && decision.DefectCode != null)
                {
                    throw new InvalidDataException("Only a defect review disposition can carry a defect code.");
                }
                switch (decision.Disposition)
                {
                    case C3DCellDisposition.Normal:
                        normal++;
                        break;
                    case C3DCellDisposition.Defect:
                        if (activeDefectCodes?.Contains(decision.DefectCode) != true)
                        {
                            throw new InvalidDataException("A defect needs an active defect code from the pinned label book.");
                        }
                        defect++;
                        break;
                    case C3DCellDisposition.Ignored:
                    case C3DCellDisposition.Deferred:
                        if (string.IsNullOrWhiteSpace(decision.Reason))
                        {
                            throw new InvalidDataException("An ignored or deferred C3D cell requires an exclusion reason.");
                        }
                        if (decision.Disposition == C3DCellDisposition.Ignored)
                        {
                            ignored++;
                        }
                        else
                        {
                            deferred++;
                        }
                        break;
                    default:
                        throw new InvalidDataException("Only normal, defect, ignored and deferred are explicit C3D review dispositions.");
                }
                if (!decisions.TryAdd(index, decision))
                {
                    throw new InvalidDataException("C3D review dispositions overlap at a source cell.");
                }
            }

            var counts = new C3DGridReviewCounts(normal, defect, source.ValidSampleCount - decisions.Count, source.InvalidSampleCount, ignored, deferred);
            return new C3DGridReview(source, decisions, counts, labelBookRevisionSha256);
        }

        /// <summary>Visit remaining valid cells in source row order, including the reasons for deferrals.</summary>
        public IEnumerable<C3DCellReview> EnumeratePendingCells()
        {
            for (int row = 0; row < GridHeight; row++)
            {
                for (int column = 0; column < GridWidth; column++)
                {
                    C3DCellReview cell = GetCell(row, column);
                    if (cell.Disposition is C3DCellDisposition.Unreviewed or C3DCellDisposition.Deferred)
                    {
                        yield return cell;
                    }
                }
            }
        }

        public C3DCellReview GetCell(int row, int column)
        {
            int index = source.GetIndex(row, column);
            if (decisions.TryGetValue(index, out C3DCellReview decision))
            {
                return decision;
            }
            return new C3DCellReview(row, column,
                source.IsValidAtIndex(index) ? C3DCellDisposition.Unreviewed : C3DCellDisposition.SensorInvalid);
        }
    }
}
