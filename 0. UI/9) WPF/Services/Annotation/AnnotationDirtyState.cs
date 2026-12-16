using System;

namespace MvcVisionSystem
{
    /// <summary>
    /// Owns the current unsaved-annotation reason without owning presentation,
    /// persistence, or crash-recovery behavior.
    /// </summary>
    public sealed class AnnotationDirtyState
    {
        private string reason = string.Empty;

        internal long Revision { get; private set; }

        public string Reason => reason;

        public bool IsDirty => !string.IsNullOrWhiteSpace(reason);

        public void MarkDirty(string value, string fallbackReason)
        {
            Revision++;
            reason = string.IsNullOrWhiteSpace(value)
                ? fallbackReason ?? string.Empty
                : value;
        }

        public void Clear()
        {
            Revision++;
            reason = string.Empty;
        }
    }
}
