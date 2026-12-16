using MvcVisionSystem._3._Communication.Integration;
using OpenVisionLab;
using System;
using System.Collections.Generic;
using System.Linq;

namespace MvcVisionSystem
{
    public sealed class C3DRejectionDraft : WpfObservableViewModel
    {
        private static readonly string[] Keys = { "Select", "MissingMask", "ExcessMask", "WrongDefect", "BadSource", "Other" };
        private int reasonIndex;
        private string detail = "";

        internal C3DRejectionDraft(string identity)
        {
            Identity = identity;
            Reasons = Array.AsReadOnly(Keys.Select(key => OpenVisionLanguageService.T("WpfRejection." + key)).ToArray());
        }

        public string Identity { get; }
        public IReadOnlyList<string> Reasons { get; }
        public int ReasonIndex
        {
            get => reasonIndex;
            set
            {
                if ((uint)value >= Reasons.Count || !SetProperty(ref reasonIndex, value)) return;
                OnPropertyChanged(nameof(IsOther));
                OnPropertyChanged(nameof(CanSubmit));
            }
        }

        public bool IsOther => Reason == C3DRejectionReason.Other;
        public string Detail
        {
            get => detail;
            set
            {
                if (!SetProperty(ref detail, value ?? "")) return;
                OnPropertyChanged(nameof(DetailCountText));
                OnPropertyChanged(nameof(IsDetailTooLong));
                OnPropertyChanged(nameof(CanSubmit));
            }
        }

        private int DetailLength => detail.AsSpan().Trim().Length;
        public string DetailCountText => $"{DetailLength} / {C3DReviewRejectionStore.MaximumDetailLength}";
        public bool IsDetailTooLong => DetailLength > C3DReviewRejectionStore.MaximumDetailLength;
        public bool CanSubmit => reasonIndex > 0 && (!IsOther || DetailLength > 0 && !IsDetailTooLong
            && !detail.Any(char.IsControl) && !detail.Contains('\u2028') && !detail.Contains('\u2029')
            && C3DReviewRejectionStore.GetDetailEncodingError(detail) == null);
        internal C3DRejectionReason Reason => (C3DRejectionReason)reasonIndex;

        internal static string Describe(C3DRejectionFile file)
        {
            if (file == null) return "";
            string reason = OpenVisionLanguageService.T("WpfRejection." + file.Reason);
            if (file.Reason == C3DRejectionReason.Other) reason += " · " + file.Detail;
            return string.Format(OpenVisionLanguageService.T("WpfRejection.Status"), reason);
        }
    }
}
