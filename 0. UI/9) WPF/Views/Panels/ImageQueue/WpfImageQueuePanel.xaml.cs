using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using ComboBox = System.Windows.Controls.ComboBox;
using TextBox = System.Windows.Controls.TextBox;
using UserControl = System.Windows.Controls.UserControl;
using WpfUiButton = Wpf.Ui.Controls.Button;

namespace MvcVisionSystem
{
    public partial class WpfImageQueuePanel : UserControl
    {
        // At this scale the per-row WPF live-filter bindings dominate catalog load and memory.
        internal const int LargeQueueMinimumCount = 10000;

        private IEnumerable<WpfImageQueueItem> queueItems;
        private readonly HashSet<WpfImageQueueItem> observedRows = new HashSet<WpfImageQueueItem>();
        private DispatcherOperation columnWidthRefresh;
        private DispatcherOperation queueFilterRefresh;
        private WpfImageQueueItem pendingQueueFilterRow;
        private DispatcherOperation queuePositionRestore;
        private bool queueUnloaded;

        public WpfImageQueuePanel()
        {
            InitializeComponent();
            ImageQueueGrid.Unloaded += ImageQueueGrid_Unloaded;
            ImageQueueGrid.PreviewMouseDown += (_, _) => CancelQueuePositionRestore();
            ImageQueueGrid.PreviewMouseWheel += (_, _) => CancelQueuePositionRestore();
            ImageQueueGrid.PreviewKeyDown += (_, _) => CancelQueuePositionRestore();
        }

        public WpfImageQueuePanelViewModel ViewModel => DataContext as WpfImageQueuePanelViewModel;

        public ComboBox FilterBox => ImageQueueFilterBox;
        public TextBox SearchBox => ImageQueueSearchBox;
        public DataGrid QueueGrid => ImageQueueGrid;
        public TextBlock PanelTitleTextBlock => ImageQueuePanelTitleText;
        public TextBlock CurrentFolderPathTextBlock => CurrentImageFolderPathText;
        public WpfUiButton OpenCurrentFolderButton => OpenCurrentImageFolderButton;
        public WpfUiButton OpenSelectedButton => OpenSelectedQueueImageButton;
        public WpfUiButton DetectSelectedButton => DetectSelectedQueueButton;
        public WpfUiButton BatchDetectButton => BatchDetectQueueButton;
        public WpfUiButton TemplateBatchButton => TemplateBatchQueueButton;
        public WpfUiButton RetryFailedButton => RetryFailedQueueButton;
        public WpfUiButton StopBatchButton => StopBatchQueueButton;
        public WpfUiButton QueueFilterAll => QueueFilterAllButton;
        public WpfUiButton QueueFilterCandidate => QueueFilterCandidateButton;
        public WpfUiButton QueueFilterFailed => QueueFilterFailedButton;
        public WpfUiButton QueueFilterConfirmed => QueueFilterConfirmedButton;
        public WpfUiButton QueueFilterSkipped => QueueFilterSkippedButton;
        public WpfUiButton QueueFilterNoCandidate => QueueFilterNoCandidateButton;
        public TextBlock QueueFilterAllTextBlock => QueueFilterAllText;
        public TextBlock QueueFilterCandidateTextBlock => QueueFilterCandidateText;
        public TextBlock QueueFilterFailedTextBlock => QueueFilterFailedText;
        public TextBlock QueueFilterConfirmedTextBlock => QueueFilterConfirmedText;
        public TextBlock QueueFilterSkippedTextBlock => QueueFilterSkippedText;
        public TextBlock QueueFilterNoCandidateTextBlock => QueueFilterNoCandidateText;
        public ICollectionView QueueView { get; private set; }
        internal bool IsLargeQueue { get; private set; }
        public string SearchText => SearchBox?.Text ?? string.Empty;
        public WpfImageQueueItem SelectedItem => QueueGrid?.SelectedItem as WpfImageQueueItem;

        public ICollectionView InitializeQueue(IEnumerable<WpfImageQueueItem> items)
        {
            CancelQueuePositionRestore();
            CancelQueueFilterRefresh();
            StopObservingQueueRows();
            if (queueItems is INotifyCollectionChanged oldSource)
                CollectionChangedEventManager.RemoveHandler(oldSource, QueueItems_CollectionChanged);
            if (QueueView?.Filter == (Predicate<object>)ShouldShowQueueItem)
                QueueView.Filter = null;

            queueItems = items;
            if (items is INotifyCollectionChanged newSource)
            {
                // Observe the bulk reset before the collection view creates its replacement filter bindings.
                CollectionChangedEventManager.AddHandler(newSource, QueueItems_CollectionChanged);
            }

            FilterBox.SelectedIndex = 0;
            QueueView = CollectionViewSource.GetDefaultView(items);
            QueueView.Filter = ShouldShowQueueItem;
            ConfigureLiveFiltering();
            UpdateQueueFilteringMode();
            QueueGrid.ItemsSource = QueueView;
            RefreshQueueColumnWidth();
            return QueueView;
        }

        private void ImageQueueGrid_Loaded(object sender, RoutedEventArgs e)
        {
            if (queueUnloaded)
            {
                queueUnloaded = false;
                UpdateQueueFilteringMode();
                RefreshQueueView();
            }

            RefreshQueueColumnWidth();
        }

        private void ImageQueueGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (e.WidthChanged) RefreshQueueColumnWidth();
        }

        private void RefreshQueueColumnWidth(bool deferRefresh = true)
        {
            if (QueueGrid.ActualWidth <= 0 || QueueGrid.Columns.Count == 0 || QueueGrid.Columns.Count(column => column.Visibility == Visibility.Visible) != 1) return;
            DataGridColumn column = QueueGrid.Columns[0];
            if (!column.Width.IsStar) return;
            double starWeight = column.Width.Value;
            column.Width = DataGridLength.Auto;
            column.Width = new DataGridLength(starWeight, DataGridLengthUnitType.Star);
            if (!deferRefresh || !QueueGrid.IsLoaded || columnWidthRefresh?.Status == DispatcherOperationStatus.Pending
                || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
            columnWidthRefresh = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                columnWidthRefresh = null;
                if (QueueGrid.IsLoaded) RefreshQueueColumnWidth(deferRefresh: false);
            }));
        }

        private void ImageQueueGrid_Unloaded(object sender, RoutedEventArgs e)
        {
            columnWidthRefresh?.Abort();
            columnWidthRefresh = null;
            queueUnloaded = true;
            CancelQueuePositionRestore();
            CancelQueueFilterRefresh();
            StopObservingQueueRows();
        }

        private bool ShouldShowQueueItem(object item)
        {
            return ViewModel?.ShouldShow(item as WpfImageQueueItem) ?? true;
        }

        public void RefreshQueueViewAfterItemStateChange()
        {
            if (QueueView is ICollectionViewLiveShaping liveShaping
                && liveShaping.IsLiveFiltering == true)
            {
                return;
            }

            if (IsLargeQueue)
            {
                ScheduleQueueFilterRefresh();
                return;
            }

            QueueView?.Refresh();
        }

        public void RefreshQueueView()
        {
            CancelQueueFilterRefresh();
            QueueView?.Refresh();
        }

        internal void RestoreQueuePosition(WpfImageQueueItem preferred, WpfImageQueueItem active = null)
        {
            CancelQueuePositionRestore();
            if (!IsLargeQueue || queueUnloaded || (preferred == null && active == null) || Dispatcher.HasShutdownStarted)
                return;

            WpfImageQueuePanelViewModel viewModel = ViewModel;
            WpfImageQueueItem selected = SelectedItem;
            var sort = viewModel?.SelectedCandidateSort;
            var filter = viewModel?.SelectedFilter;
            string search = viewModel?.SearchText;
            queuePositionRestore = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                queuePositionRestore = null;
                WpfImageQueueItem current = SelectedItem;
                if (!ReferenceEquals(viewModel, ViewModel) || viewModel?.SelectedCandidateSort != sort
                    || viewModel?.SelectedFilter != filter || viewModel?.SearchText != search
                    || (current != null && !ReferenceEquals(current, selected)))
                    return;

                WpfImageQueueItem item = IsVisibleQueueItem(current) ? current
                    : IsVisibleQueueItem(preferred) ? preferred : IsVisibleQueueItem(active) ? active : null;
                if (item != null)
                    ScrollQueueItemIntoViewport(item);
            }));
        }

        private void ScrollQueueItemIntoViewport(WpfImageQueueItem item)
        {
            int index = QueueGrid.Items.IndexOf(item);
            if (index < 0)
                return;

            ScrollViewer scroll = QueueGrid.Template?.FindName("DG_ScrollViewer", QueueGrid) as ScrollViewer
                ?? FindScrollViewer(QueueGrid);
            if (scroll?.CanContentScroll != true || VirtualizingPanel.GetScrollUnit(QueueGrid) != ScrollUnit.Item
                || scroll.ViewportHeight < 1)
            {
                QueueGrid.ScrollIntoView(item);
                return;
            }

            // Logical offsets follow the filtered and sorted Items collection.
            double top = scroll.VerticalOffset;
            double viewport = scroll.ViewportHeight;
            if (index < Math.Ceiling(top) || index >= Math.Floor(top + viewport))
                scroll.ScrollToVerticalOffset(Math.Max(0, index - Math.Floor(viewport / 2)));
        }

        private static ScrollViewer FindScrollViewer(DependencyObject parent)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                ScrollViewer scroll = child as ScrollViewer ?? FindScrollViewer(child);
                if (scroll != null)
                    return scroll;
            }

            return null;
        }

        private bool IsVisibleQueueItem(WpfImageQueueItem item) => item != null && QueueView?.Contains(item) == true;

        private void CancelQueuePositionRestore()
        {
            queuePositionRestore?.Abort();
            queuePositionRestore = null;
        }

        private void QueueItems_CollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            CancelQueuePositionRestore();
            CancelQueueFilterRefresh();
            bool wasLarge = IsLargeQueue;
            UpdateQueueFilteringMode();
            if (!IsLargeQueue || !wasLarge || queueUnloaded)
                return;

            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                StopObservingQueueRows();
                ObserveQueueRows();
                return;
            }

            if (e.OldItems != null)
            {
                foreach (WpfImageQueueItem item in e.OldItems)
                {
                    if (item != null && observedRows.Remove(item))
                        item.PropertyChanged -= QueueRow_PropertyChanged;
                }
            }

            if (e.NewItems != null)
            {
                foreach (WpfImageQueueItem item in e.NewItems)
                    ObserveQueueRow(item);
            }
        }

        private void UpdateQueueFilteringMode()
        {
            IsLargeQueue = queueItems != null && queueItems.TryGetNonEnumeratedCount(out int count) && count >= LargeQueueMinimumCount;
            if (QueueView is ICollectionViewLiveShaping liveShaping && liveShaping.CanChangeLiveFiltering)
            {
                bool enableLiveFiltering = !IsLargeQueue;
                if (liveShaping.IsLiveFiltering != enableLiveFiltering)
                    liveShaping.IsLiveFiltering = enableLiveFiltering;
            }

            if (IsLargeQueue && !queueUnloaded)
            {
                if (observedRows.Count == 0)
                    ObserveQueueRows();
            }
            else
            {
                StopObservingQueueRows();
            }
        }

        private void ObserveQueueRows()
        {
            foreach (WpfImageQueueItem item in queueItems)
                ObserveQueueRow(item);
        }

        private void ObserveQueueRow(WpfImageQueueItem item)
        {
            if (item != null && observedRows.Add(item))
                item.PropertyChanged += QueueRow_PropertyChanged;
        }

        private void StopObservingQueueRows()
        {
            foreach (WpfImageQueueItem item in observedRows)
                item.PropertyChanged -= QueueRow_PropertyChanged;

            observedRows.Clear();
        }

        private void QueueRow_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is null or "" or nameof(WpfImageQueueItem.FileName)
                or nameof(WpfImageQueueItem.ReviewState) or nameof(WpfImageQueueItem.QualityReviewState)
                or nameof(WpfImageQueueItem.HasSavedLabelFile) or nameof(WpfImageQueueItem.HasSavedNoObjectLabel)
                or nameof(WpfImageQueueItem.IsLabeled) or nameof(WpfImageQueueItem.IsSaveRequired)
                or nameof(WpfImageQueueItem.AnomalyReviewState) or nameof(WpfImageQueueItem.IsAnomalyReviewItem)
                or nameof(WpfImageQueueItem.SessionCandidateCount) or nameof(WpfImageQueueItem.LabelSuspicionCount)
                or nameof(WpfImageQueueItem.HasInferenceResult) or nameof(WpfImageQueueItem.InferenceIsNg)
                or nameof(WpfImageQueueItem.DatasetSplit) or nameof(WpfImageQueueItem.CandidateUncertainty))
                ScheduleQueueFilterRefresh(sender as WpfImageQueueItem);
        }

        private void CancelQueueFilterRefresh()
        {
            queueFilterRefresh?.Abort();
            queueFilterRefresh = null;
            pendingQueueFilterRow = null;
        }

        private void ScheduleQueueFilterRefresh(WpfImageQueueItem changedRow = null)
        {
            WpfImageQueuePanelViewModel viewModel = ViewModel;
            if (queueUnloaded || Dispatcher.HasShutdownStarted
                || viewModel == null || (viewModel.SelectedFilter == WpfImageQueueFilter.All
                    && !viewModel.IsRecommendationMode && (!viewModel.IsInferencePresentation || viewModel.InferenceFilterIndex == 0)
                    && string.IsNullOrWhiteSpace(viewModel.SearchText)))
                return;

            if (queueFilterRefresh != null)
            {
                // A follow-up status refresh can share the row notification already queued.
                if (changedRow != null && !ReferenceEquals(pendingQueueFilterRow, changedRow))
                    pendingQueueFilterRow = null;
                return;
            }

            pendingQueueFilterRow = changedRow;
            queueFilterRefresh = Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(() =>
            {
                queueFilterRefresh = null;
                WpfImageQueueItem row = pendingQueueFilterRow;
                pendingQueueFilterRow = null;
                if (QueueView is IEditableCollectionView { IsAddingNew: true } or IEditableCollectionView { IsEditingItem: true })
                    return;

                if (row != null && QueueView is ListCollectionView { GroupDescriptions.Count: 0 } view)
                {
                    // CommitEdit reapplies the view's filter and sort to this row without replacing it.
                    view.EditItem(row);
                    view.CommitEdit();
                }
                else
                {
                    QueueView?.Refresh();
                }
            }));
        }

        private void ConfigureLiveFiltering()
        {
            if (!(QueueView is ICollectionViewLiveShaping liveShaping)
                || !liveShaping.CanChangeLiveFiltering)
            {
                return;
            }

            liveShaping.LiveFilteringProperties.Clear();
            liveShaping.LiveFilteringProperties.Add(nameof(WpfImageQueueItem.FileName));
            liveShaping.LiveFilteringProperties.Add(nameof(WpfImageQueueItem.IsLabeled));
            liveShaping.LiveFilteringProperties.Add(nameof(WpfImageQueueItem.HasSavedLabelFile));
            liveShaping.LiveFilteringProperties.Add(nameof(WpfImageQueueItem.IsSaveRequired));
            liveShaping.LiveFilteringProperties.Add(nameof(WpfImageQueueItem.ReviewState));
            liveShaping.LiveFilteringProperties.Add(nameof(WpfImageQueueItem.QualityReviewState));
            liveShaping.LiveFilteringProperties.Add(nameof(WpfImageQueueItem.AnomalyReviewState));
            liveShaping.LiveFilteringProperties.Add(nameof(WpfImageQueueItem.IsAnomalyReviewItem));
            liveShaping.LiveFilteringProperties.Add(nameof(WpfImageQueueItem.SessionCandidateCount));
            liveShaping.LiveFilteringProperties.Add(nameof(WpfImageQueueItem.LabelSuspicionCount));
        }
    }
}
