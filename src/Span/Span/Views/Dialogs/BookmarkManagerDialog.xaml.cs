using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Span.Models;
using Span.Services;
using Windows.Graphics;

namespace Span.Views.Dialogs;

public sealed class ConnectionFilterRow
{
    public string? Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Tip { get; init; } = string.Empty;
}

public sealed class BookmarkRow
{
    public required LocationBookmark Bookmark { get; init; }
    public string Name => Bookmark.Name;
    public string ConnectionName { get; init; } = string.Empty;
    public string LocalText => string.IsNullOrWhiteSpace(Bookmark.LocalPath)
        ? "—"
        : Bookmark.LocalPath!;
    public string RemoteText => string.IsNullOrWhiteSpace(Bookmark.RemotePath)
        ? "—"
        : Bookmark.RemotePath!;
    public string Tooltip =>
        $"{Bookmark.Name}\n{LocalText}\n{RemoteText}";
}

public sealed partial class BookmarkManagerDialog : Window
{
    private readonly LocalizationService _loc;
    private readonly ConnectionManagerService _connections;
    private readonly string? _initialConnectionId;
    private readonly ObservableCollection<BookmarkRow> _rows = new();
    private readonly List<ConnectionFilterRow> _filters = new();
    private readonly TaskCompletionSource _closed = new();
    private List<BookmarkRow> _allRows = new();

    public event Action<LocationBookmark>? OpenRequested;
    public Task ClosedTask => _closed.Task;

    public BookmarkManagerDialog(
        ConnectionManagerService connections,
        string? connectionId = null)
    {
        _connections = connections;
        _initialConnectionId = connectionId;
        _loc = (App.Current.Services.GetService(typeof(LocalizationService))
                as LocalizationService)!;

        this.InitializeComponent();

        try { AppWindow.Resize(new SizeInt32(960, 680)); } catch { }
        Closed += (s, e) => _closed.TrySetResult();

        Title = connectionId == null
            ? (_loc.Get("Bookmark_Manager") ?? "Bookmarks")
            : string.Format(
                _loc.Get("Bookmark_HostManager") ?? "Bookmarks — {0}",
                connections.SavedConnections.FirstOrDefault(c => c.Id == connectionId)?.DisplayName
                    ?? connectionId);

        AddButton.Content = _loc.Get("Bookmark_Add");
        EditButton.Content = _loc.Get("Edit");
        DeleteButton.Content = _loc.Get("Delete");
        OpenButton.Content = _loc.Get("Open");
        SearchBox.PlaceholderText = _loc.Get("Bookmark_Search");
        FooterHint.Text = _loc.Get("Bookmark_ManagerHint");

        BookmarkList.ItemsSource = _rows;
        PopulateFilters();
        RefreshRows();
    }

    private void PopulateFilters()
    {
        _filters.Clear();
        _filters.Add(new ConnectionFilterRow
        {
            Id = null,
            Name = _loc.Get("Bookmark_AllConnections") ?? "All connections",
            Tip = _loc.Get("Bookmark_AllConnections") ?? "All connections"
        });

        foreach (var conn in _connections.SavedConnections
                     .OrderBy(c => GetGroupPath(c.GroupId) ?? string.Empty, StringComparer.CurrentCultureIgnoreCase)
                     .ThenBy(c => c.DisplayName, StringComparer.CurrentCultureIgnoreCase))
        {
            var groupPath = GetGroupPath(conn.GroupId);
            _filters.Add(new ConnectionFilterRow
            {
                Id = conn.Id,
                Name = string.IsNullOrWhiteSpace(groupPath)
                    ? conn.DisplayName
                    : $"{groupPath} / {conn.DisplayName}",
                Tip = conn.ToUri()
            });
        }

        ConnectionFilterList.ItemsSource = _filters;
        var selected = _filters.FirstOrDefault(f =>
                           string.Equals(f.Id, _initialConnectionId, StringComparison.OrdinalIgnoreCase))
                       ?? _filters[0];
        ConnectionFilterList.SelectedItem = selected;
    }

    private void RefreshRows()
    {
        var filter = (ConnectionFilterList.SelectedItem as ConnectionFilterRow)?.Id;
        string search = SearchBox.Text?.Trim() ?? string.Empty;

        var connNames = _connections.SavedConnections.ToDictionary(
            c => c.Id, c => c.DisplayName, StringComparer.OrdinalIgnoreCase);
        var connGroupPaths = _connections.SavedConnections.ToDictionary(
            c => c.Id, c => GetGroupPath(c.GroupId), StringComparer.OrdinalIgnoreCase);

        _allRows = _connections.Bookmarks
            .Where(b => filter == null ||
                        string.Equals(b.ConnectionId, filter, StringComparison.OrdinalIgnoreCase))
            .Where(b => string.IsNullOrEmpty(search) ||
                        b.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
                        (b.LocalPath?.Contains(search, StringComparison.CurrentCultureIgnoreCase) ?? false) ||
                        (b.RemotePath?.Contains(search, StringComparison.CurrentCultureIgnoreCase) ?? false))
            .OrderBy(b => b.ConnectionId == null
                ? string.Empty
                : connNames.TryGetValue(b.ConnectionId, out var n) ? n : b.ConnectionId,
                StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(b => b.Order)
            .Select(b => new BookmarkRow
            {
                Bookmark = b,
                ConnectionName = b.ConnectionId != null &&
                                 connNames.TryGetValue(b.ConnectionId, out var name)
                    ? (string.IsNullOrWhiteSpace(
                          connGroupPaths.TryGetValue(b.ConnectionId, out var groupPath) ? groupPath : null)
                        ? name
                        : $"{groupPath} / {name}")
                    : (_loc.Get("Bookmark_Global") ?? "Global")
            })
            .ToList();

        _rows.Clear();
        foreach (var row in _allRows)
            _rows.Add(row);

        EmptyText.Text = _loc.Get("Bookmark_ManagerEmpty") ?? "No bookmarks yet.";
        EmptyText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CountText.Text = string.Format(
            _loc.Get("Bookmark_Count") ?? "{0} bookmark(s)", _rows.Count);
        UpdateButtons();
    }

    private void OnConnectionFilterChanged(object sender, SelectionChangedEventArgs e)
        => RefreshRows();

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
        => RefreshRows();

    private void OnBookmarkSelectionChanged(object sender, SelectionChangedEventArgs e)
        => UpdateButtons();

    private void UpdateButtons()
    {
        int count = BookmarkList.SelectedItems.Count;
        EditButton.IsEnabled = count == 1;
        OpenButton.IsEnabled = count == 1;
        DeleteButton.IsEnabled = count > 0;
    }

    private async void OnAddClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var filter = (ConnectionFilterList.SelectedItem as ConnectionFilterRow)?.Id;
            var dialog = new BookmarkEditDialog(_connections, connectionId: filter)
            {
                XamlRoot = this.Content.XamlRoot
            };

            if (await dialog.ShowAsync() == ContentDialogResult.Primary &&
                dialog.ResultBookmark != null)
            {
                dialog.ResultBookmark.Order = _connections.Bookmarks.Count;
                _connections.AddBookmark(dialog.ResultBookmark);
                RefreshRows();
            }
        }
        catch (Exception ex)
        {
            Helpers.DebugLogger.Log($"[BookmarkManager] Add failed: {ex.Message}");
        }
    }

    private async void OnEditClick(object sender, RoutedEventArgs e)
    {
        if (BookmarkList.SelectedItem is not BookmarkRow row) return;

        try
        {
            var dialog = new BookmarkEditDialog(_connections, row.Bookmark)
            {
                XamlRoot = this.Content.XamlRoot
            };

            if (await dialog.ShowAsync() == ContentDialogResult.Primary &&
                dialog.ResultBookmark != null)
            {
                _connections.UpdateBookmark(dialog.ResultBookmark);
                RefreshRows();
            }
        }
        catch (Exception ex)
        {
            Helpers.DebugLogger.Log($"[BookmarkManager] Edit failed: {ex.Message}");
        }
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        var ids = BookmarkList.SelectedItems
            .OfType<BookmarkRow>()
            .Select(r => r.Bookmark.Id)
            .ToList();

        if (ids.Count == 0) return;

        _connections.RemoveBookmarks(ids);
        RefreshRows();
    }

    private void OnOpenClick(object sender, RoutedEventArgs e)
    {
        if (BookmarkList.SelectedItem is not BookmarkRow row) return;
        OpenBookmark(row.Bookmark);
    }

    private void OnBookmarkDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (BookmarkList.SelectedItem is BookmarkRow row)
            OpenBookmark(row.Bookmark);
    }

    private string? GetGroupPath(string? groupId)
    {
        if (string.IsNullOrEmpty(groupId)) return null;

        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = _connections.Groups.FirstOrDefault(g => g.Id == groupId);

        while (current != null && seen.Add(current.Id))
        {
            names.Insert(0, current.Name);
            current = string.IsNullOrEmpty(current.ParentId)
                ? null
                : _connections.Groups.FirstOrDefault(g => g.Id == current.ParentId);
        }

        return names.Count == 0 ? null : string.Join(" / ", names);
    }

    private void OpenBookmark(LocationBookmark bookmark)
    {
        bookmark.LastUsedAt = DateTime.Now;
        _connections.UpdateBookmark(bookmark);
        OpenRequested?.Invoke(bookmark);
        Close();
    }
}
