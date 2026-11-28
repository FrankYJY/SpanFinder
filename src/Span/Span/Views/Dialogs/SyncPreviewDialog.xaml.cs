using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Span.Services;
using Span.ViewModels;

namespace Span.Views.Dialogs
{
    /// <summary>동기화 전 파일별 선택/미러 삭제를 확인하는 대화상자.</summary>
    public sealed partial class SyncPreviewDialog : ContentDialog
    {
        private readonly LocalizationService _loc;

        public ObservableCollection<SyncPreviewItem> Items { get; } = new();

        public IReadOnlyList<SyncFilePair> SelectedPairs => Items
            .Where(i => i.IsSelected && i.Pair != null)
            .Select(i => i.Pair!)
            .ToList();

        public IReadOnlyList<SyncDeleteEntry> SelectedDeletions => Items
            .Where(i => i.IsSelected && i.Delete != null)
            .Select(i => i.Delete!)
            .ToList();

        public SyncPreviewDialog()
        {
            _loc = (App.Current.Services.GetService(typeof(LocalizationService))
                    as LocalizationService)!;
            this.InitializeComponent();

            Title = _loc.Get("Sync_Title");
            PrimaryButtonText = _loc.Get("Sync_Start");
            CloseButtonText = _loc.Get("Cancel");
            SelectAllButton.Content = _loc.Get("Sync_SelectAll");
            SelectNoneButton.Content = _loc.Get("Sync_SelectNone");

            Items.CollectionChanged += OnItemsChanged;
        }

        public void Configure(FolderSyncPlan plan, bool mirror)
        {
            foreach (var pair in plan.FilesToCopy)
                Items.Add(SyncPreviewItem.FromPair(pair));

            foreach (var deletion in plan.FilesToDelete)
                Items.Add(SyncPreviewItem.FromDelete(deletion));

            string summary = string.Format(
                _loc.Get(plan.TwoWay ? "Sync_SummaryTwoWay" : "Sync_Summary"),
                plan.FilesToCopy.Count,
                TransferJob.FormatBytes(plan.TotalBytes),
                plan.IdenticalCount,
                plan.TwoWay ? plan.ReverseCount : plan.DestinationNewerCount);

            if (mirror && plan.FilesToDelete.Count > 0)
            {
                summary += "\n" + string.Format(
                    _loc.Get("Sync_SummaryDelete"), plan.FilesToDelete.Count);
            }

            if (plan.Errors.Count > 0)
            {
                summary += "\n" + string.Format(
                    _loc.Get("Sync_Errors"), plan.Errors.Count);
            }

            SummaryText.Text = summary;
            NoteText.Text = _loc.Get(mirror ? "Sync_NoteMirror" : "Sync_Note");
            UpdateSelectionCount();
        }

        private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.NewItems != null)
            {
                foreach (var item in e.NewItems.OfType<SyncPreviewItem>())
                    item.PropertyChanged += OnItemPropertyChanged;
            }

            if (e.OldItems != null)
            {
                foreach (var item in e.OldItems.OfType<SyncPreviewItem>())
                    item.PropertyChanged -= OnItemPropertyChanged;
            }

            UpdateSelectionCount();
        }

        private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SyncPreviewItem.IsSelected))
                UpdateSelectionCount();
        }

        private void UpdateSelectionCount()
        {
            int selected = Items.Count(i => i.IsSelected);
            SelectionCountText.Text = string.Format(
                _loc.Get("Sync_SelectedCount"), selected, Items.Count);
            IsPrimaryButtonEnabled = selected > 0;
        }

        private void OnSelectAllClick(object sender, RoutedEventArgs e)
        {
            foreach (var item in Items)
                item.IsSelected = true;
        }

        private void OnSelectNoneClick(object sender, RoutedEventArgs e)
        {
            foreach (var item in Items)
                item.IsSelected = false;
        }
    }
}
