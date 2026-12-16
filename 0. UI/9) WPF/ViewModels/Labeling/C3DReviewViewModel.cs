using MvcVisionSystem._3._Communication.Integration;
using OpenVisionLab;
using OpenVisionLab.Integration.Contracts;
using OpenVisionLab.Mvvm;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;

namespace MvcVisionSystem
{
    public sealed record C3DReviewRow(Guid TransactionId, string IdentityText, string CaptureText)
    {
        internal C3DReviewSourceIdentity Source { get; init; }
        public string RejectionText { get; init; } = "";
        public bool HasRejection => RejectionText.Length != 0;
    }

    public sealed class C3DReviewViewModel : WpfObservableViewModel, IDisposable
    {
        private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        private readonly HashSet<string> reportedErrors = new(StringComparer.Ordinal);
        private FileSystemWatcher watcher;
        private LabelingIntegrationReviewInbox inbox;
        private Func<bool> mayOpen;
        private Func<bool> confirmDiscard;
        private Func<string> pickPointCloud;
        private Func<C3DReviewRecipe> getRecipe;
        private Action<string> log;
        private long revision;
        private long scannedRevision = -1;
        private int watcherFailed;
        private bool discovering;
        private bool reading;
        private object pendingOpen;
        private bool eligible;
        private bool closing;
        private bool disposed;
        private bool isOpening;
        private bool openFailed;
        private IReadOnlyList<C3DReviewRow> rows = Array.Empty<C3DReviewRow>();
        private C3DReviewSession session;
        private C3DReviewSourceIdentity previous;
        private C3DRejectionFile rejection;
        private Func<C3DRejectionDraft, bool> requestRejection;
        private Action rejectionFailed;
        private bool rejecting, reasonOpen;
        private string listedRecipe;
        private string mismatchedRecipe;

        public C3DReviewViewModel()
        {
            Shapes = new ImageShapeWorkspace(() => !disposed && !closing && !reading && WorkbenchEnabled,
                OnShapeStateChanged, () => OnPropertyChanged(nameof(IsSaving)));
            OpenCommand = new RelayCommand<C3DReviewRow>(row => _ = OpenAsync(row), CanOpen);
            OpenPointCloudCommand = new RelayCommand(() => _ = OpenPointCloudAsync(null), CanOpenPointCloud);
            CloseCommand = new RelayCommand(() => TryClose(confirmDiscard), () => IsActive && !closing && !IsSaving && EditorEnabled);
            PreviousCommand = new RelayCommand(() => _ = OpenAsync(PreviousRow(), true), CanReturn);
            RejectCommand = new RelayCommand(() => _ = RejectAsync(), CanReject);
            SkipCommand = new RelayCommand(Skip, () => session?.IsHeightMap == true && !closing && !IsSaving && EditorEnabled);
            SaveCommand = new RelayCommand(() => _ = SaveAsync(), CanSave);
        }

        public IReadOnlyList<C3DReviewRow> Rows => rows;
        public ImageShapeWorkspace Shapes { get; }
        public bool IsOpening => isOpening || Shapes.IsOpening;
        public bool IsSaving => rejecting || session?.IsSaving == true || PointCloud?.IsSaving == true || Shapes.Session?.IsSaving == true;
        public bool EditorEnabled => !isOpening && !rejecting && !reasonOpen;
        public bool Is3DActive => session != null || IsPointCloudActive;
        public bool IsActive => Is3DActive || Shapes.IsActive;
        public bool IsPointCloudActive => PointCloud != null;
        public PointCloudSession PointCloud { get; private set; }
        public bool PointCloudOpenFailed { get; private set; }
        public string PointCloudOpenErrorText => mismatchedRecipe == null
            ? OpenVisionLanguageService.T("WpfPointCloud.OpenFailed")
            : string.Format(OpenVisionLanguageService.T("WpfPointCloud.RecipeMismatch"), mismatchedRecipe);
        public bool WorkbenchEnabled => !IsOpening && !IsActive;
        public bool HasList => eligible;
        public bool OpenFailed => openFailed;
        public C3DReviewSession Session => session;
        public RelayCommand<C3DReviewRow> OpenCommand { get; }
        public RelayCommand OpenPointCloudCommand { get; }
        public RelayCommand CloseCommand { get; }
        public string PreviousIdentity => PreviousRow() is { } row ? $"{row.IdentityText} · {row.CaptureText}" : "";
        public RelayCommand PreviousCommand { get; }
        public RelayCommand RejectCommand { get; }
        public RelayCommand SkipCommand { get; }
        public RelayCommand SaveCommand { get; }

        internal bool BlocksAutomaticReview => discovering || reading || !WorkbenchEnabled;

        internal void Configure(Func<bool> mayOpenReview, Func<bool> discard, Action<string> report,
            Func<C3DReviewRecipe> currentRecipe, Func<string> selectPointCloud)
        {
            pickPointCloud = selectPointCloud;
            getRecipe = currentRecipe;
            mayOpen = mayOpenReview;
            confirmDiscard = discard;
            log = report;
        }

        internal void ConfigureRejection(Func<C3DRejectionDraft, bool> request, Action failed)
        {
            requestRejection = request;
            rejectionFailed = failed;
        }

        internal async Task RefreshAsync(LabelingIntegrationReviewInbox source, bool canList)
        {
            if (disposed)
                return;
            if (inbox != source)
            {
                previous = null;
                Interlocked.Increment(ref revision);
            }
            inbox = source;
            if (eligible != canList)
            {
                eligible = canList;
                if (!eligible)
                {
                    SetOpenFailed(false);
                    SetPointCloudError(false);
                    CancelOpen();
                }
                OnPropertyChanged(nameof(HasList));
            }
            if (!eligible || inbox == null || discovering || reading || !WorkbenchEnabled)
                return;

            var recipe = getRecipe();
            if (recipe.Name != listedRecipe)
            {
                listedRecipe = recipe.Name;
                previous = null;
                Interlocked.Increment(ref revision);
            }
            long version;
            try
            {
                EnsureWatcher(source);
                version = Interlocked.Read(ref revision);
                if (watcher == null || scannedRevision == version)
                    return;
            }
            catch (Exception error) when (IsInputFailure(error))
            {
                Report(error.Message);
                return;
            }

            discovering = true;
            CommandManager.InvalidateRequerySuggested();
            var errors = new List<string>();
            C3DReviewRow[] discovered = await Task.Run(() =>
            {
                try
                {
                    return source.DiscoverC3D(errors.Add)
                        .Select(candidate => ToRow(candidate, source.Configuration.WorkspaceRoot, recipe, errors)).ToArray();
                }
                catch (Exception error) when (IsInputFailure(error))
                {
                    errors.Add(error.Message);
                    return null;
                }
            }).ConfigureAwait(false);

            if (dispatcher.HasShutdownStarted)
                return;
            await dispatcher.InvokeAsync(() =>
            {
                discovering = false;
                CommandManager.InvalidateRequerySuggested();
                if (disposed || inbox != source || !recipe.Matches(getRecipe()))
                    return;
                scannedRevision = version;
                foreach (string error in errors)
                    Report(error);
                if (discovered != null && !rows.SequenceEqual(discovered))
                {
                    rows = discovered;
                    OnPropertyChanged(nameof(Rows));
                    OnPropertyChanged(nameof(PreviousIdentity));
                    OnPropertyChanged(nameof(HasList));
                    CommandManager.InvalidateRequerySuggested();
                }
            }, DispatcherPriority.Background);
        }

        public bool ConfirmClose(Func<bool> confirm)
        {
            if (closing || IsSaving || reasonOpen)
                return false;
            session?.EndPointer();
            if (session?.IsDirty != true && PointCloud?.IsDirty != true
                && Shapes.Session is not ({ IsDirty: true } or { HasDraft: true }))
                return true;
            closing = true;
            try
            {
                return confirm?.Invoke() == true;
            }
            finally
            {
                closing = false;
            }
        }

        public bool TryClose(Func<bool> confirm)
        {
            if (!EditorEnabled || !ConfirmClose(confirm))
                return false;
            if (Shapes.IsActive)
                Shapes.Close();
            if (PointCloud != null)
            {
                PointCloudSession previous = PointCloud;
                PointCloud = null;
                NotifySession();
                previous.Dispose();
            }
            if (session != null)
            {
                previous = session.Identity;
                rejection = null;
                session.CloseAnalysis();
                session.CloseProfile();
                session = null;
                NotifySession();
            }
            return true;
        }

        internal void HandleKeyDown(KeyInputCommandArgs input)
        {
            if (input.Modifiers == ModifierKeys.Alt && input.Key == Key.F4)
                return;
            if (Shapes.IsActive && input.Modifiers == ModifierKeys.None && input.Key == Key.Enter && Shapes.Session.HasDraft)
            {
                input.Handled = true;
                if (!input.IsRepeat && !IsSaving)
                    Shapes.Session.Finish();
                return;
            }
            if (input.Modifiers == ModifierKeys.None && input.Key is Key.Tab or Key.Enter or Key.Space)
                return;
            if (input.Modifiers == ModifierKeys.Shift && input.Key == Key.Tab)
                return;
            input.Handled = true;
            if (closing || rejecting || reasonOpen || input.IsRepeat && input.Key == Key.Escape)
                return;
            if (input.Key == Key.Escape && input.Modifiers == ModifierKeys.None)
            {
                if (Shapes.IsOpening)
                    Shapes.CancelOpen();
                else if (IsOpening)
                    CancelOpen();
                else if (Shapes.Session is { } editor && (editor.HasDraft || editor.IsDragging))
                    editor.Cancel();
                else if (PointCloud != null)
                    PointCloud.Cancel();
                else if (session?.IsAnalysis == true)
                    session.CloseAnalysis();
                else
                    TryClose(confirmDiscard);
                return;
            }
            if (IsOpening) return;
            if (Shapes.Session is { } shapes)
            {
                RelayCommand action = (input.Key, input.Modifiers) switch
                {
                    (Key.Z, ModifierKeys.Control) => shapes.UndoCommand,
                    (Key.Y, ModifierKeys.Control) or (Key.Z, ModifierKeys.Control | ModifierKeys.Shift) => shapes.RedoCommand,
                    (Key.S, ModifierKeys.Control) => SaveCommand,
                    (Key.Delete, ModifierKeys.None) => shapes.DeleteCommand,
                    (Key.F, ModifierKeys.None) => shapes.FitCommand,
                    _ => null
                };
                if (!input.IsRepeat && action?.CanExecute(null) == true)
                    action.Execute(null);
                return;
            }
            if (PointCloud != null)
            {
                RelayCommand action = (input.Key, input.Modifiers) switch
                {
                    (Key.Z, ModifierKeys.Control) => PointCloud.UndoCommand,
                    (Key.Y, ModifierKeys.Control) or (Key.Z, ModifierKeys.Control | ModifierKeys.Shift) => PointCloud.RedoCommand,
                    (Key.S, ModifierKeys.Control) => SaveCommand,
                    _ => null
                };
                if (!input.IsRepeat && action?.CanExecute(null) == true)
                    action.Execute(null);
                return;
            }
            if (session?.IsHeightMap != true)
                return;
            if (input.Modifiers == ModifierKeys.Control && input.Key is Key.Enter or Key.S or Key.R or Key.Right or Key.Left)
            {
                RelayCommand action = input.Key switch
                {
                    Key.Enter => session.ConfirmCommand,
                    Key.S => SaveCommand,
                    Key.R => RejectCommand,
                    Key.Right => SkipCommand,
                    _ => PreviousCommand
                };
                if (!input.IsRepeat && action.CanExecute(null)) action.Execute(null);
                return;
            }
            RelayCommand command = (input.Key, input.Modifiers) switch
            {
                (Key.Z, ModifierKeys.Control) => session.UndoCommand,
                (Key.Y, ModifierKeys.Control) or (Key.Z, ModifierKeys.Control | ModifierKeys.Shift) => session.RedoCommand,
                (Key.B, ModifierKeys.None) => session.BrushCommand,
                (Key.E, ModifierKeys.None) => session.EraserCommand,
                (Key.H, ModifierKeys.None) => session.PanCommand,
                (Key.F, ModifierKeys.None) => session.FitCommand,
                _ => null
            };
            if (command?.CanExecute(null) == true)
                command.Execute(null);
        }

        internal void HandleKeyUp(KeyInputCommandArgs input)
        {
            input.Handled = input.Key is not (Key.Tab or Key.Enter or Key.Space);
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            OpenVisionLanguageService.LanguageChanged -= OnPointCloudLanguageChanged;
            Shapes.Dispose();
            StopWatcher();
            CancelPendingOpen();
            session?.CloseAnalysis();
            session?.CloseProfile();
            session = null;
            PointCloud?.Dispose();
            PointCloud = null;
            requestRejection = null;
            rejectionFailed = null;
            previous = null;
            pickPointCloud = null;
            inbox = null;
            mayOpen = null;
            confirmDiscard = null;
            getRecipe = null;
            log = null;
        }

        private bool CanOpenPointCloud() => !disposed && !reading && WorkbenchEnabled && eligible && mayOpen?.Invoke() == true;

        internal async Task OpenPointCloudAsync(string path)
        {
            if (!CanOpenPointCloud())
                return;

            using var request = new CancellationTokenSource();
            CancellationToken token = request.Token;
            pendingOpen = request;
            reading = true;
            SetOpening(true);
            var recipe = getRecipe?.Invoke();
            PointCloudSession prepared = null;
            Exception openError = null;
            try
            {
                path ??= pickPointCloud?.Invoke();
                if (!string.IsNullOrWhiteSpace(path) && pendingOpen == request)
                {
                    SetOpenFailed(false);
                    SetPointCloudError(false);
                    prepared = await Task.Run(() =>
                        new PointCloudSession(path, PointCloudInput.ReadCancellable(path, token), recipe, token), token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Release the single-reader gate on the dispatcher after the read has stopped.
            }
            catch (Exception error) when (IsInputFailure(error) || error is NotSupportedException)
            {
                openError = error;
            }

            try
            {
                if (dispatcher.HasShutdownStarted)
                    return;
                await dispatcher.InvokeAsync(() =>
                {
                    reading = false;
                    CommandManager.InvalidateRequerySuggested();
                    if (disposed || pendingOpen != request)
                        return;
                    pendingOpen = null;
                    if (eligible && mayOpen?.Invoke() == true && (recipe == null || recipe.Matches(getRecipe())))
                    {
                        if (prepared != null)
                        {
                            PointCloud = prepared;
                            prepared = null;
                            NotifySession();
                        }
                        else if (openError != null)
                        {
                            Report(openError.Message);
                            SetPointCloudError(true, PointCloudLabelStore.MismatchedRecipe(openError));
                        }
                    }
                    SetOpening(false);
                }, DispatcherPriority.Background);
            }
            catch (OperationCanceledException) when (dispatcher.HasShutdownStarted)
            {
                // The window closed before the queued session could be installed.
            }
            finally
            {
                if (dispatcher.HasShutdownStarted)
                    Interlocked.CompareExchange(ref pendingOpen, null, request);
                prepared?.Dispose();
            }
        }

        private void OnPointCloudLanguageChanged(object sender, EventArgs args) =>
            OnPropertyChanged(nameof(PointCloudOpenErrorText));

        private void SetPointCloudError(bool value, string savedRecipe = null)
        {
            if (PointCloudOpenFailed == value && mismatchedRecipe == savedRecipe)
                return;
            OpenVisionLanguageService.LanguageChanged -= OnPointCloudLanguageChanged;
            if (value)
                OpenVisionLanguageService.LanguageChanged += OnPointCloudLanguageChanged;
            mismatchedRecipe = savedRecipe;
            PointCloudOpenFailed = value;
            OnPropertyChanged(nameof(PointCloudOpenErrorText));
            OnPropertyChanged(nameof(PointCloudOpenFailed));
        }

        private bool CanOpen(C3DReviewRow row) => !disposed && !reading && !discovering && WorkbenchEnabled && eligible && inbox != null
            && row != null && rows.Contains(row) && mayOpen?.Invoke() == true;

        private C3DReviewRow PreviousRow() => previous == null ? null : rows.FirstOrDefault(item => item.Source == previous);

        private bool CanReturn() => !disposed && !reading && !discovering && !closing && EditorEnabled
            && !Shapes.IsActive && PointCloud == null && eligible && inbox != null && previous != null
            && previous.TransactionId != session?.TransactionId && (session == null || session.IsHeightMap && session.CanSwitchView)
            && getRecipe()?.Name == previous.Recipe && PreviousRow() != null && mayOpen?.Invoke() == true;

        private async Task OpenAsync(C3DReviewRow row, bool returning = false)
        {
            if (returning ? row == null || !CanReturn() || row.Source != previous : !CanOpen(row))
                return;

            LabelingIntegrationReviewInbox source = inbox;
            C3DReviewRecipe recipe = getRecipe();
            object request = new();
            pendingOpen = request;
            reading = true;
            SetOpenFailed(false);
            SetPointCloudError(false);
            SetOpening(true);
            var active = session;
            C3DRejectionFile lastRejection = null;
            C3DReviewSession prepared = null;
            string errorText = null;
            try
            {
                prepared = await Task.Run(() =>
                {
                    C3DReviewCandidate candidate = source.ReadC3D(row.TransactionId);
                    C3DReviewSourceIdentity identity = C3DReviewSourceIdentity.From(candidate, recipe.Name);
                    if (identity != row.Source)
                        throw new InvalidDataException("The listed source changed before opening.");
                    try { lastRejection = C3DReviewRejectionStore.ReadLatest(source.Configuration.WorkspaceRoot, identity); }
                    catch (Exception error) when (IsInputFailure(error))
                    {
                        // A corrupt rejection cannot hide an otherwise intact saved mask.
                        errorText = error.Message;
                    }
                    IndustrialLabelBookRevision book = C3DReviewRevisionStore.LoadBook(recipe);
                    C3DReviewRevisionFile latest = C3DReviewRevisionStore.ReadLatest(source.Configuration.WorkspaceRoot, identity, candidate.Source, book);
                    bool requiresCorrection = latest != null && lastRejection != null
                        && lastRejection.LabelBookSha256 == book?.RevisionSha256 && lastRejection.MaskSha256 == latest.Sha256;
                    return new C3DReviewSession(candidate, identity, book, latest, requiresCorrection);
                }).ConfigureAwait(false);
            }
            catch (Exception error) when (IsInputFailure(error))
            {
                errorText = error.Message;
            }

            if (dispatcher.HasShutdownStarted)
                return;
            await dispatcher.InvokeAsync(() =>
            {
                reading = false;
                CommandManager.InvalidateRequerySuggested();
                if (disposed || pendingOpen != request)
                    return;
                pendingOpen = null;
                if (inbox == source && eligible && mayOpen?.Invoke() == true && recipe.Matches(getRecipe()))
                {
                    if (prepared != null && session == active && (active == null || ConfirmClose(confirmDiscard))
                        && !disposed && inbox == source && eligible && recipe.Matches(getRecipe()))
                    {
                        if (active != null)
                        {
                            previous = active.Identity;
                            active.CloseAnalysis();
                            active.CloseProfile();
                        }
                        session = prepared;
                        rejection = lastRejection;
                        NotifySession();
                    }
                    if (errorText != null)
                    {
                        Report(errorText);
                        SetOpenFailed(true);
                        Interlocked.Increment(ref revision);
                    }
                }
                SetOpening(false);
            }, DispatcherPriority.Background);
        }

        private bool CanReject() => !disposed && !closing && !reading && EditorEnabled && eligible && inbox != null
            && session is { IsHeightMap: true, CanSwitchView: true } && requestRejection != null && mayOpen?.Invoke() == true;

        private async Task RejectAsync()
        {
            if (!CanReject()) return;
            var source = inbox;
            var active = session;
            var recipe = getRecipe();
            var recorded = rejection;
            var identity = active.Identity;
            if (identity.Recipe != recipe.Name) return;
            var draft = new C3DRejectionDraft(active.ReviewIdentityText);
            reasonOpen = true;
            CommandManager.InvalidateRequerySuggested();
            try
            {
                if (!requestRejection(draft) || !draft.CanSubmit) return;
            }
            finally
            {
                reasonOpen = false;
                CommandManager.InvalidateRequerySuggested();
            }
            bool Current() => !disposed && active == session && source == inbox && eligible && recipe.Matches(getRecipe())
                && mayOpen?.Invoke() == true;
            if (!Current() || !ConfirmClose(confirmDiscard) || !Current()) return;

            var reason = draft.Reason;
            var detail = draft.IsOther ? draft.Detail.Trim() : null;
            rejecting = true;
            OnPropertyChanged(nameof(IsSaving));
            OnPropertyChanged(nameof(EditorEnabled));
            CommandManager.InvalidateRequerySuggested();
            C3DRejectionFile saved = null;
            try
            {
                bool CanCommit() => !dispatcher.HasShutdownStarted && dispatcher.Invoke(Current);
                saved = await Task.Run(() => C3DReviewRejectionStore.Save(source, recipe, identity, active.BookSha256,
                    active.Saved, reason, detail, CanCommit, recorded));
            }
            catch (Exception error) when (IsInputFailure(error) || error is OperationCanceledException)
            {
                if (!disposed) Report(error.Message);
            }
            finally
            {
                rejecting = false;
                OnPropertyChanged(nameof(IsSaving));
                OnPropertyChanged(nameof(EditorEnabled));
                CommandManager.InvalidateRequerySuggested();
            }
            if (disposed || active != session) return;
            if (saved == null)
            {
                rejectionFailed?.Invoke();
                return;
            }
            UpdateRejectionRow(identity, saved);
            // The user approved discarding this specific draft before the record was published.
            TryClose(() => true);
        }

        private void UpdateRejectionRow(C3DReviewSourceIdentity identity, C3DRejectionFile file)
        {
            string text = C3DRejectionDraft.Describe(file);
            rows = rows.Select(row => row.Source == identity ? row with { RejectionText = text } : row).ToArray();
            OnPropertyChanged(nameof(Rows));
            OnPropertyChanged(nameof(PreviousIdentity));
            Interlocked.Increment(ref revision);
        }

        private void Skip()
        {
            if (session?.IsHeightMap == true)
                TryClose(confirmDiscard);
        }

        private bool CanSave() => !disposed && !closing && EditorEnabled && (Shapes.Session?.CanSave == true
            || eligible && (PointCloud?.CanSave == true || inbox != null && session?.CanSave == true));

        private async Task SavePointCloudAsync(PointCloudSession active)
        {
            bool CanCommit() => !dispatcher.HasShutdownStarted && dispatcher.Invoke(() =>
                !disposed && PointCloud == active && eligible && mayOpen?.Invoke() == true && active.Recipe.Matches(getRecipe()));
            try
            {
                Task saving = active.SaveLabelsAsync(CanCommit);
                OnPropertyChanged(nameof(IsSaving));
                await saving;
            }
            catch (Exception error) when (IsInputFailure(error) || error is OperationCanceledException)
            {
                Report(error.Message);
            }
            finally { OnPropertyChanged(nameof(IsSaving)); }
        }

        private async Task SaveAsync()
        {
            if (!CanSave())
                return;
            if (Shapes.IsActive)
            {
                await Shapes.SaveAsync(Report);
                return;
            }
            if (PointCloud != null)
            {
                await SavePointCloudAsync(PointCloud);
                return;
            }
            C3DReviewSession active = session;
            LabelingIntegrationReviewInbox source = inbox;
            C3DReviewRecipe recipe = getRecipe();
            C3DReviewDefect defect = C3DReviewDefect.From(active.SelectedDefect.BookClass);
            active.BeginSave();
            OnPropertyChanged(nameof(IsSaving));

            bool CanCommit() => !dispatcher.HasShutdownStarted && dispatcher.Invoke(() =>
                !disposed && session == active && inbox == source && eligible && mayOpen?.Invoke() == true && recipe.Matches(getRecipe()));

            C3DReviewRevisionFile saved = null;
            HashSet<int> baseline = null;
            string errorText = null;
            try
            {
                (saved, baseline) = await Task.Run(() =>
                {
                    int[] cells = active.OrderedCells();
                    var snapshot = cells.ToHashSet();
                    C3DReviewRevisionFile file = C3DReviewRevisionStore.Save(source, recipe, active.Identity,
                        active.BookSha256, active.Saved, defect, cells, CanCommit);
                    return (file, snapshot);
                }).ConfigureAwait(false);
            }
            catch (Exception error) when (IsInputFailure(error) || error is OperationCanceledException)
            {
                errorText = error.Message;
            }

            if (dispatcher.HasShutdownStarted)
                return;
            await dispatcher.InvokeAsync(() =>
            {
                if (disposed || session != active)
                    return;
                active.FinishSave(saved, baseline);
                if (saved != null) UpdateRejectionRow(active.Identity, null);
                OnPropertyChanged(nameof(IsSaving));
                if (errorText != null)
                    Report(errorText);
            });
        }

        private void CancelPendingOpen()
        {
            if (pendingOpen is CancellationTokenSource pointCloudRead)
                pointCloudRead.Cancel();
            pendingOpen = null;
        }

        private void CancelOpen()
        {
            CancelPendingOpen();
            SetOpening(false);
        }

        private void SetOpening(bool value)
        {
            if (!SetProperty(ref isOpening, value, nameof(IsOpening)))
                return;
            OnPropertyChanged(nameof(EditorEnabled));
            OnPropertyChanged(nameof(WorkbenchEnabled));
            CommandManager.InvalidateRequerySuggested();
        }

        private void SetOpenFailed(bool value)
        {
            if (SetProperty(ref openFailed, value, nameof(OpenFailed)))
                OnPropertyChanged(nameof(HasList));
        }

        private void OnShapeStateChanged()
        {
            OnPropertyChanged(nameof(IsOpening));
            OnPropertyChanged(nameof(IsSaving));
            OnPropertyChanged(nameof(IsActive));
            OnPropertyChanged(nameof(WorkbenchEnabled));
            CommandManager.InvalidateRequerySuggested();
        }

        private void NotifySession()
        {
            OnPropertyChanged(nameof(Session));
            OnPropertyChanged(nameof(PointCloud));
            OnPropertyChanged(nameof(IsPointCloudActive));
            OnPropertyChanged(nameof(Is3DActive));
            OnPropertyChanged(nameof(PreviousIdentity));
            OnPropertyChanged(nameof(IsActive));
            OnPropertyChanged(nameof(WorkbenchEnabled));
            CommandManager.InvalidateRequerySuggested();
        }

        private static C3DReviewRow ToRow(C3DReviewCandidate candidate, string workspace, C3DReviewRecipe recipe, List<string> errors)
        {
            var identity = candidate.IndustrialIdentity;
            var source = C3DReviewSourceIdentity.From(candidate, recipe.Name);
            C3DRejectionFile file = null;
            try
            {
                var head = C3DReviewRejectionStore.ReadLatest(workspace, source);
                if (head != null)
                {
                    var book = C3DReviewRevisionStore.LoadBook(recipe);
                    if (head.LabelBookSha256 == book?.RevisionSha256
                        && head.MaskSha256 == C3DReviewRevisionStore.ReadLatest(workspace, source, candidate.Source, book)?.Sha256)
                        file = head;
                }
            }
            catch (Exception error) when (IsInputFailure(error)) { errors.Add(error.Message); }
            return new C3DReviewRow(candidate.TransactionId, $"{identity.LotId} · {identity.SpecimenId} · {identity.PartId}",
                $"{identity.CaptureId} · {candidate.Source.Width} × {candidate.Source.Height}")
                { Source = source, RejectionText = C3DRejectionDraft.Describe(file) };
        }

        private void EnsureWatcher(LabelingIntegrationReviewInbox source)
        {
            string root = LabelingIntegrationExchange.RequireContainedPath(
                source.Configuration.ExchangeRoot, IntegrationTransactionLayout.TransactionsDirectoryName);
            if (watcher != null && (Interlocked.Exchange(ref watcherFailed, 0) != 0 || !Directory.Exists(root)))
            {
                StopWatcher();
                Interlocked.Increment(ref revision);
            }
            if (watcher != null)
                return;
            if (!Directory.Exists(root))
            {
                if (rows.Count > 0)
                {
                    rows = Array.Empty<C3DReviewRow>();
                    OnPropertyChanged(nameof(Rows));
                    OnPropertyChanged(nameof(HasList));
                }
                return;
            }

            var created = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            created.Changed += OnInboxChanged;
            created.Created += OnInboxChanged;
            created.Deleted += OnInboxChanged;
            created.Renamed += OnInboxChanged;
            created.Error += OnWatcherError;
            try
            {
                created.EnableRaisingEvents = true;
                watcher = created;
                Interlocked.Increment(ref revision);
            }
            catch
            {
                created.Dispose();
                throw;
            }
        }

        private void StopWatcher()
        {
            watcher?.Dispose();
            watcher = null;
        }

        private void OnInboxChanged(object sender, FileSystemEventArgs args) => Interlocked.Increment(ref revision);

        private void OnWatcherError(object sender, ErrorEventArgs args) => Interlocked.Exchange(ref watcherFailed, 1);

        private void Report(string error)
        {
            if (reportedErrors.Add(error))
                log?.Invoke(error);
        }

        private static bool IsInputFailure(Exception error) => error is IOException or UnauthorizedAccessException
            or ArgumentException or InvalidDataException or ObjectDisposedException or System.Text.Json.JsonException
            or Newtonsoft.Json.JsonException or IntegrationContractException;
    }
}
