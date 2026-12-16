using MvcVisionSystem.Yolo;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace MvcVisionSystem._3._Communication.Integration
{
    public sealed record C3DMultiViewSourceRevision(int Number, string Sha256);
    public readonly record struct C3DMultiViewRgbEdit(int PixelId, bool Included);

    [Flags]
    public enum C3DMultiViewChange { None = 0, Calibration = 1, SourceRevision = 2, Selection = 4, ManualRgbEdit = 8 }

    public sealed record C3DMultiViewRevision(int Number, string Sha256, string PreviousSha256,
        C3DMultiViewSourceRevision Source, string CalibrationSha256, IReadOnlyList<int> GridCells,
        IReadOnlyList<int> ProjectedPixels, IReadOnlyList<int> AddedPixels, IReadOnlyList<int> RemovedPixels,
        IReadOnlyList<C3DMultiViewRgbEdit> ManualEdits, IReadOnlyList<int> ManualConflictPixels,
        IReadOnlyList<int> EffectivePixels, C3DMultiViewChange Change, string InvalidatedApprovalSha256,
        string ApprovedRevisionSha256, string Reviewer, DateTimeOffset RecordedUtc)
    {
        public bool IsApproved => ApprovedRevisionSha256 != null;
    }

    /// <summary>Explicit review history for one defect and one paired capture. Callers supply the current
    /// saved source revision and calibration; approval records a decision without writing either source mask.</summary>
    public sealed class C3DMultiViewReview
    {
        private const int MaximumRevisionBytes = 256 * 1024 * 1024;
        private enum ActionKind { Project, EditRgb, Approve }

        private sealed record IdentityPin(string LotId, string SpecimenId, string PartId, string CaptureId);

        // Batch positions are not part of the pair's identity.
        private sealed record PairPin(C3DAcquisitionMeasurement Rgb, C3DAcquisitionMeasurement Height,
            IdentityPin Identity, int RgbWidth, int RgbHeight)
        {
            public static PairPin From(C3DRgbProjection projection)
            {
                var identity = projection.Pair.Identity;
                return new PairPin(projection.Pair.Rgb, projection.Pair.Height,
                    new IdentityPin(identity.LotId, identity.SpecimenId, identity.PartId, identity.CaptureId),
                    projection.RgbWidth, projection.RgbHeight);
            }
        }

        private sealed record Entry(int Schema, int Number, string PreviousSha256, string DefectId, PairPin Pair,
            ActionKind Action, C3DMultiViewSourceRevision Source, string CalibrationSha256,
            int[] GridCells, C3DMultiViewRgbEdit[] Edits, string Reviewer, DateTimeOffset RecordedUtc);

        private readonly string directory;
        private readonly PairPin pair;
        private readonly object gate = new();
        private readonly List<C3DMultiViewRevision> revisions = new();

        private C3DMultiViewReview(string directory, string defectId, C3DRgbProjection projection)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(defectId);
            ArgumentNullException.ThrowIfNull(projection);
            this.directory = Path.GetFullPath(directory);
            DefectId = defectId;
            pair = PairPin.From(projection);
        }

        public string DefectId { get; }
        public C3DMultiViewRevision Current { get { lock (gate) return revisions[^1]; } }
        public IReadOnlyList<C3DMultiViewRevision> History { get { lock (gate) return Array.AsReadOnly(revisions.ToArray()); } }

        // Use a dedicated directory for this defect's revision files.
        public static C3DMultiViewReview Create(string directory, string defectId, C3DRgbProjection projection,
            C3DMultiViewSourceRevision source, IEnumerable<int> gridCells)
        {
            var review = new C3DMultiViewReview(directory, defectId, projection);
            review.Propose(null, projection, source, gridCells);
            return review;
        }

        public C3DMultiViewRevision Propose(string expectedHeadSha256, C3DRgbProjection projection,
            C3DMultiViewSourceRevision source, IEnumerable<int> gridCells) =>
            Append(expectedHeadSha256, projection, source, ActionKind.Project, gridCells.Distinct().Order().ToArray(), null, null);

        public C3DMultiViewRevision EditRgb(string expectedHeadSha256, C3DRgbProjection projection,
            C3DMultiViewSourceRevision source, IEnumerable<C3DMultiViewRgbEdit> edits) =>
            Append(expectedHeadSha256, projection, source, ActionKind.EditRgb, null, edits.OrderBy(edit => edit.PixelId).ToArray(), null);

        public C3DMultiViewRevision Approve(string expectedHeadSha256, C3DRgbProjection projection,
            C3DMultiViewSourceRevision source, string reviewer) =>
            Append(expectedHeadSha256, projection, source, ActionKind.Approve, null, null, reviewer);

        public static C3DMultiViewReview Load(string directory, string defectId, C3DRgbProjection currentProjection,
            C3DMultiViewSourceRevision currentSource, string expectedHeadSha256, Func<string, C3DRgbProjection> resolveHistoricalProjection)
        {
            var review = new C3DMultiViewReview(directory, defectId, currentProjection);
            C3DRgbProjection projection = currentProjection;
            foreach (string path in review.RevisionPaths())
            {
                if (path != review.RevisionPath(review.revisions.Count + 1))
                    throw new InvalidDataException("The multi-view revision sequence has a gap or an invalid file name.");
                var snapshot = LabelingIntegrationFileSnapshot.Read(path, MaximumRevisionBytes);
                byte[] bytes = snapshot.GetBytes();
                Entry entry;
                try
                {
                    entry = JsonSerializer.Deserialize<Entry>(bytes);
                }
                catch (JsonException error)
                {
                    throw new InvalidDataException("The multi-view revision is malformed.", error);
                }
                if (entry == null || !IsSha256(entry.CalibrationSha256)
                    || !bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(entry)))
                    throw new InvalidDataException("The multi-view revision is malformed.");
                if (entry.Action == ActionKind.Project && entry.CalibrationSha256 != projection?.Calibration.Sha256)
                    projection = entry.CalibrationSha256 == currentProjection.Calibration.Sha256
                        ? currentProjection
                        : resolveHistoricalProjection?.Invoke(entry.CalibrationSha256);
                review.revisions.Add(review.Replay(entry, snapshot.Sha256, projection));
            }
            C3DMultiViewRevision current = review.revisions.LastOrDefault();
            if (current == null || current.Sha256 != expectedHeadSha256 || current.Source != currentSource
                || current.CalibrationSha256 != currentProjection.Calibration.Sha256)
                throw new InvalidDataException("The multi-view history does not match the current source, calibration and revision.");
            return review;
        }

        private C3DMultiViewRevision Append(string expectedHeadSha256, C3DRgbProjection projection,
            C3DMultiViewSourceRevision source, ActionKind action, int[] cells, C3DMultiViewRgbEdit[] edits, string reviewer)
        {
            ArgumentNullException.ThrowIfNull(projection);
            lock (gate)
            {
                string currentHead = revisions.LastOrDefault()?.Sha256;
                string[] paths = RevisionPaths();
                if (currentHead != expectedHeadSha256 || paths.Length != revisions.Count
                    || (paths.Length > 0 && (paths[^1] != RevisionPath(revisions.Count)
                        || LabelingIntegrationFileSnapshot.Read(paths[^1], MaximumRevisionBytes).Sha256 != currentHead)))
                    throw new InvalidDataException("The multi-view review changed. Reopen the latest revision.");

                var entry = new Entry(1, revisions.Count + 1, currentHead, DefectId, pair, action, source,
                    projection.Calibration.Sha256, cells, edits, reviewer, DateTimeOffset.UtcNow);
                var snapshot = new LabelingIntegrationFileSnapshot(JsonSerializer.SerializeToUtf8Bytes(entry));
                if (snapshot.ByteLength > MaximumRevisionBytes)
                    throw new InvalidDataException("The multi-view revision exceeds its byte limit.");
                C3DMultiViewRevision revision = Replay(entry, snapshot.Sha256, projection);
                AnnotationFilePersistence.WriteAtomically(RevisionPath(entry.Number), snapshot.WriteNew, overwriteExisting: false);
                revisions.Add(revision);
                return revision;
            }
        }

        private C3DMultiViewRevision Replay(Entry entry, string sha256, C3DRgbProjection projection)
        {
            C3DMultiViewRevision previous = revisions.LastOrDefault();
            if (entry.Schema != 1 || entry.Number != revisions.Count + 1 || entry.PreviousSha256 != previous?.Sha256
                || entry.DefectId != DefectId || entry.Pair != pair || entry.RecordedUtc == default
                || projection == null || PairPin.From(projection) != pair || entry.CalibrationSha256 != projection.Calibration.Sha256
                || entry.Source == null || entry.Source.Number < 1 || !IsSha256(entry.Source.Sha256))
                throw new InvalidDataException("The multi-view revision does not match its defect, capture pair, calibration or source.");

            IReadOnlyList<int> cells = previous?.GridCells, projected = previous?.ProjectedPixels;
            IReadOnlyList<int> added = previous?.AddedPixels, removed = previous?.RemovedPixels;
            IReadOnlyList<C3DMultiViewRgbEdit> edits = previous?.ManualEdits ?? Array.Empty<C3DMultiViewRgbEdit>();
            C3DMultiViewChange change = C3DMultiViewChange.None;
            string approvedRevision = null;
            if (entry.Action == ActionKind.Project)
            {
                if (entry.Edits != null || entry.Reviewer != null || entry.GridCells == null || entry.GridCells.Length == 0
                    || !entry.GridCells.SequenceEqual(entry.GridCells.Distinct().Order())
                    || entry.GridCells.Any(cell => (uint)cell >= projection.Grid.SampleCount || !projection.Grid.IsValidAtIndex(cell)))
                    throw new InvalidDataException("A projection requires an explicit selection of valid source grid cells.");
                if (previous != null)
                {
                    if (entry.Source.Number < previous.Source.Number
                        || (entry.Source.Number == previous.Source.Number && entry.Source != previous.Source)
                        || (entry.Source.Number > previous.Source.Number && revisions.Any(revision => revision.Source.Sha256 == entry.Source.Sha256)))
                        throw new InvalidDataException("The saved grid review revision is stale or its fingerprint has changed.");
                    if (entry.Source != previous.Source) change |= C3DMultiViewChange.SourceRevision;
                    if (entry.CalibrationSha256 != previous.CalibrationSha256) change |= C3DMultiViewChange.Calibration;
                    if (!entry.GridCells.SequenceEqual(cells)) change |= C3DMultiViewChange.Selection;
                    if (change == C3DMultiViewChange.None)
                        throw new InvalidDataException("The current projection already covers this selection and source.");
                }
                cells = Array.AsReadOnly(entry.GridCells);
                projected = Array.AsReadOnly(projection.Project(cells).ToArray());
                added = Array.AsReadOnly(projected.Except(previous?.ProjectedPixels ?? Array.Empty<int>()).ToArray());
                removed = Array.AsReadOnly((previous?.ProjectedPixels ?? Array.Empty<int>()).Except(projected).ToArray());
            }
            else
            {
                if (previous == null || entry.GridCells != null || entry.Source != previous.Source
                    || entry.CalibrationSha256 != previous.CalibrationSha256)
                    throw new InvalidDataException("Review the projection from the current source and calibration first.");
                if (entry.Action == ActionKind.EditRgb && entry.Reviewer == null)
                {
                    long pixelCount = (long)pair.RgbWidth * pair.RgbHeight;
                    if (entry.Edits == null || entry.Edits.Length == 0 || entry.Edits.Any(edit => edit.PixelId < 0 || edit.PixelId >= pixelCount)
                        || !entry.Edits.Select(edit => edit.PixelId).SequenceEqual(entry.Edits.Select(edit => edit.PixelId).Distinct().Order()))
                        throw new InvalidDataException("RGB edits must address distinct pixels in the pinned RGB image.");
                    var byPixel = edits.ToDictionary(edit => edit.PixelId);
                    foreach (var edit in entry.Edits) byPixel[edit.PixelId] = edit;
                    edits = Array.AsReadOnly(byPixel.Values.OrderBy(edit => edit.PixelId).ToArray());
                    change = C3DMultiViewChange.ManualRgbEdit;
                }
                else if (entry.Action == ActionKind.Approve && entry.Edits == null
                    && !string.IsNullOrWhiteSpace(entry.Reviewer) && !previous.IsApproved)
                {
                    approvedRevision = previous.Sha256;
                }
                else
                {
                    throw new InvalidDataException("A multi-view approval requires an unapproved current revision and a reviewer.");
                }
            }

            var included = projected.ToHashSet();
            var conflicts = edits.Where(edit => included.Contains(edit.PixelId) != edit.Included).Select(edit => edit.PixelId).ToArray();
            included.UnionWith(edits.Where(edit => edit.Included).Select(edit => edit.PixelId));
            included.ExceptWith(edits.Where(edit => !edit.Included).Select(edit => edit.PixelId));
            return new C3DMultiViewRevision(entry.Number, sha256, entry.PreviousSha256, entry.Source, entry.CalibrationSha256,
                cells, projected, added, removed, edits, Array.AsReadOnly(conflicts), Array.AsReadOnly(included.Order().ToArray()),
                change, previous?.IsApproved == true ? previous.Sha256 : null, approvedRevision, entry.Reviewer, entry.RecordedUtc);
        }

        private string[] RevisionPaths() => Directory.Exists(directory)
            ? Directory.EnumerateFileSystemEntries(directory, "*.json").Order(StringComparer.Ordinal).ToArray()
            : Array.Empty<string>();

        private string RevisionPath(int revision) => LabelingIntegrationExchange.RequireContainedPath(
            directory, revision.ToString("D10", CultureInfo.InvariantCulture) + ".json");

        private static bool IsSha256(string value) => value?.Length == 64 && value.All(Uri.IsHexDigit)
            && value == value.ToUpperInvariant();
    }
}
