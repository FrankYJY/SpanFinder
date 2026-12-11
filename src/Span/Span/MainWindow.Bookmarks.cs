using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Span.Models;
using Span.Services;
using Span.Views.Dialogs;

namespace Span;

public sealed partial class MainWindow
{
    private sealed record BookmarkContext(
        string? ConnectionId,
        string? LocalPath,
        string? RemotePath);

    private ConnectionManagerService BookmarkConnections =>
        App.Current.Services.GetRequiredService<ConnectionManagerService>();

    private void OnBookmarkItemTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is Grid grid && grid.DataContext is LocationBookmark bookmark)
            _ = OpenBookmarkAsync(bookmark);
    }

    private async void OnManageBookmarksClick(object sender, RoutedEventArgs e)
        => await ShowBookmarkManagerAsync(null);

    private async void OnHostBookmarksClick(object sender, RoutedEventArgs e)
    {
        var context = GetBookmarkContext();
        if (context.ConnectionId == null) return;
        await ShowBookmarkManagerAsync(context.ConnectionId);
    }

    private async Task ShowBookmarkManagerAsync(string? connectionId)
    {
        try
        {
            var dialog = new BookmarkManagerDialog(BookmarkConnections, connectionId);
            dialog.OpenRequested += bookmark => _ = OpenBookmarkAsync(bookmark);
            dialog.Activate();
            await dialog.ClosedTask;
        }
        catch (Exception ex)
        {
            Helpers.DebugLogger.Log($"[Bookmarks] Manager failed: {ex.Message}");
        }
        finally
        {
            UpdateBookmarkButtonsState();
        }
    }

    private async void OnTogglePathBookmarkClick(object sender, RoutedEventArgs e)
    {
        var context = GetBookmarkContext();
        if (context.RemotePath == null)
        {
            ViewModel.ShowToast(
                _loc.Get("Bookmark_OnlyRemoteHint") ??
                "Open a remote connection to bookmark its folders.");
            return;
        }

        var existing = FindBookmarkForContext(context);
        if (existing != null)
        {
            BookmarkConnections.RemoveBookmark(existing.Id);
            ViewModel.ShowToast(_loc.Get("Bookmark_Removed") ?? "Bookmark removed.");
            UpdateBookmarkButtonsState();
            return;
        }

        var edit = new BookmarkEditDialog(
            BookmarkConnections,
            connectionId: context.ConnectionId,
            localPath: context.LocalPath,
            remotePath: context.RemotePath)
        {
            XamlRoot = this.Content.XamlRoot
        };

        if (await edit.ShowAsync() == ContentDialogResult.Primary &&
            edit.ResultBookmark != null)
        {
            edit.ResultBookmark.Order = BookmarkConnections.Bookmarks.Count;
            BookmarkConnections.AddBookmark(edit.ResultBookmark);
            ViewModel.ShowToast(_loc.Get("Bookmark_Added") ?? "Bookmark added.");
        }

        UpdateBookmarkButtonsState();
    }

    private BookmarkContext GetBookmarkContext()
    {
        try
        {
            var active = ViewModel.ActiveExplorer;
            var other = ViewModel.ActivePane == ActivePane.Left
                ? ViewModel.RightExplorer
                : ViewModel.Explorer;

            string? activePath = active?.CurrentPath;
            if (string.IsNullOrWhiteSpace(activePath))
                return new BookmarkContext(null, null, null);

            if (FileSystemRouter.IsRemotePath(activePath))
            {
                var conn = FindSavedConnectionForRemotePath(activePath);
                string? local = other?.CurrentPath;
                if (local != null &&
                    (FileSystemRouter.IsRemotePath(local) || !Directory.Exists(local)))
                    local = null;

                return new BookmarkContext(conn?.Id, local, activePath);
            }

            if (Directory.Exists(activePath))
            {
                string? remote = other?.CurrentPath;
                if (remote != null && !FileSystemRouter.IsRemotePath(remote))
                    remote = null;

                var conn = remote == null ? null : FindSavedConnectionForRemotePath(remote);
                return new BookmarkContext(conn?.Id, activePath, remote);
            }
        }
        catch (Exception ex)
        {
            Helpers.DebugLogger.Log($"[Bookmarks] Context failed: {ex.Message}");
        }

        return new BookmarkContext(null, null, null);
    }

    private string? GetGroupPathForConnection(ConnectionInfo conn)
    {
        var groups = BookmarkConnections.Groups;
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = groups.FirstOrDefault(g => g.Id == conn.GroupId);

        while (current != null && seen.Add(current.Id))
        {
            names.Insert(0, current.Name);
            current = string.IsNullOrEmpty(current.ParentId)
                ? null
                : groups.FirstOrDefault(g => g.Id == current.ParentId);
        }

        return names.Count == 0 ? null : string.Join("/", names);
    }

    private string? ResolveGroupId(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        var connections = BookmarkConnections;
        string? parentId = null;
        foreach (var segment in path.Split(
                     new[] { '/', '\\' },
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var currentParent = parentId;
            var group = connections.Groups.FirstOrDefault(g =>
                string.Equals(g.ParentId, currentParent, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(g.Name, segment, StringComparison.OrdinalIgnoreCase));

            if (group == null)
            {
                group = new ConnectionGroup
                {
                    Name = segment,
                    ParentId = parentId,
                    Order = connections.Groups.Count(g => g.ParentId == parentId)
                };
                connections.Groups.Add(group);
            }

            parentId = group.Id;
        }

        _ = connections.SaveConnectionsAsync();
        return parentId;
    }

    private ConnectionInfo? FindSavedConnectionForRemotePath(string remotePath)
    {
        try
        {
            var prefix = FileSystemRouter.GetUriPrefix(remotePath);
            return BookmarkConnections.SavedConnections.FirstOrDefault(c =>
                c.Protocol != RemoteProtocol.SMB &&
                string.Equals(
                    FileSystemRouter.GetUriPrefix(c.ToUri()),
                    prefix,
                    StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return null;
        }
    }

    private LocationBookmark? FindBookmarkForContext(BookmarkContext context)
    {
        if (string.IsNullOrEmpty(context.RemotePath)) return null;

        return BookmarkConnections.Bookmarks.FirstOrDefault(b =>
            (string.IsNullOrEmpty(context.ConnectionId) ||
             string.Equals(b.ConnectionId, context.ConnectionId, StringComparison.OrdinalIgnoreCase)) &&
            string.Equals(b.RemotePath, context.RemotePath, StringComparison.OrdinalIgnoreCase));
    }

    private void UpdateBookmarkButtonsState()
    {
        try
        {
            if (HostBookmarksButton == null || TogglePathBookmarkButton == null)
                return;

            SidebarBookmarksText.Text = _loc.Get("Bookmarks") ?? "Bookmarks";
            ManageBookmarksButtonText.Text = _loc.Get("Bookmark_Manage") ?? "Manage bookmarks";

            bool special = ViewModel.CurrentViewMode is
                ViewMode.Home or ViewMode.Settings or ViewMode.ActionLog or ViewMode.RecycleBin;

            var context = special ? new BookmarkContext(null, null, null) : GetBookmarkContext();
            bool hasHost = context.ConnectionId != null;
            bool hasRemote = context.RemotePath != null;

            HostBookmarksButton.Visibility = hasHost ? Visibility.Visible : Visibility.Collapsed;
            TogglePathBookmarkButton.Visibility = hasRemote ? Visibility.Visible : Visibility.Collapsed;

            if (hasHost)
            {
                var conn = BookmarkConnections.SavedConnections.FirstOrDefault(c => c.Id == context.ConnectionId);
                string label = _loc.Get("Bookmark_HostManager") ?? "Bookmarks — {0}";
                ToolTipService.SetToolTip(HostBookmarksButton,
                    string.Format(label, conn?.DisplayName ?? context.ConnectionId));
            }

            if (hasRemote)
            {
                var existing = FindBookmarkForContext(context);
                PathBookmarkIcon.Glyph = existing != null ? "" : "";
                ToolTipService.SetToolTip(
                    TogglePathBookmarkButton,
                    existing != null
                        ? (_loc.Get("Bookmark_RemoveCurrent") ?? "Remove bookmark")
                        : (_loc.Get("Bookmark_AddCurrent") ?? "Bookmark this folder"));
            }

            UpdateRootPathButtonState();
        }
        catch (Exception ex)
        {
            Helpers.DebugLogger.Log($"[Bookmarks] Update buttons failed: {ex.Message}");
        }
    }

    internal async Task OpenBookmarkAsync(LocationBookmark bookmark)
    {
        try
        {
            if (bookmark == null) return;

            var router = App.Current.Services.GetRequiredService<FileSystemRouter>();
            var connService = BookmarkConnections;

            if (!string.IsNullOrEmpty(bookmark.ConnectionId))
            {
                var conn = connService.SavedConnections.FirstOrDefault(c => c.Id == bookmark.ConnectionId);
                if (conn != null && conn.Protocol != RemoteProtocol.SMB)
                {
                    await HandleRemoteConnectionTapped(bookmark.ConnectionId);

                    string remoteForCheck = bookmark.RemotePath ?? conn.ToUri();
                    if (router.GetConnectionForPath(remoteForCheck) == null &&
                        !await TryAutoConnectSavedRemoteAsync(remoteForCheck))
                    {
                        ViewModel.ShowToast(
                            _loc.Get("Toast_ConnectionNotFound") ?? "Connection not available.");
                        return;
                    }
                }
            }
            else if (!string.IsNullOrEmpty(bookmark.RemotePath) &&
                     FileSystemRouter.IsRemotePath(bookmark.RemotePath))
            {
                if (!await TryAutoConnectSavedRemoteAsync(bookmark.RemotePath))
                {
                    ViewModel.ShowToast(
                        _loc.Get("Toast_ConnectionNotFound") ?? "Connection not available.");
                    return;
                }
            }

            string? local = bookmark.LocalPath;
            string? remote = bookmark.RemotePath;

            if (!string.IsNullOrWhiteSpace(local) && !Directory.Exists(local))
            {
                ViewModel.ShowToast(
                    _loc.Get("Bookmark_LocalMissing") ?? "The local folder no longer exists.");
                local = null;
            }

            string? localRoot = bookmark.OpenAsRoot ? local : null;
            string? remoteRoot = bookmark.OpenAsRoot ? remote : null;

            if (!string.IsNullOrWhiteSpace(local) && !string.IsNullOrWhiteSpace(remote))
            {
                if (!ViewModel.IsSplitViewEnabled)
                {
                    ToggleSplitView();
                    await Task.Delay(180);
                }

                bool leftIsLocal =
                    ViewModel.Explorer?.CurrentPath is not { } currentLeftPath ||
                    !FileSystemRouter.IsRemotePath(currentLeftPath);

                string leftPath = leftIsLocal ? local! : remote!;
                string rightPath = leftIsLocal ? remote! : local!;

                await ViewModel.Explorer.NavigateToPath(
                    leftPath, leftIsLocal ? localRoot : remoteRoot);
                await ViewModel.RightExplorer.NavigateToPath(
                    rightPath, leftIsLocal ? remoteRoot : localRoot);
                ViewModel.ActivePane = leftIsLocal ? ActivePane.Right : ActivePane.Left;
            }
            else if (!string.IsNullOrWhiteSpace(remote))
            {
                if (ViewModel.CurrentViewMode == ViewMode.Home)
                    ViewModel.SwitchViewMode(ViewMode.MillerColumns);
                if (ViewModel.ActiveExplorer != null)
                    await ViewModel.ActiveExplorer.NavigateToPath(remote, remoteRoot);
            }
            else if (!string.IsNullOrWhiteSpace(local))
            {
                if (ViewModel.CurrentViewMode == ViewMode.Home)
                    ViewModel.SwitchViewMode(ViewMode.MillerColumns);
                if (ViewModel.ActiveExplorer != null)
                    await ViewModel.ActiveExplorer.NavigateToPath(local, localRoot);
            }

            bookmark.LastUsedAt = DateTime.Now;
            connService.UpdateBookmark(bookmark);
            ViewModel.ShowToast(string.Format(
                _loc.Get("Bookmark_Opened") ?? "Opened {0}", bookmark.Name));
            UpdateBookmarkButtonsState();
        }
        catch (Exception ex)
        {
            Helpers.DebugLogger.Log($"[Bookmarks] Open failed: {ex.Message}");
            ViewModel.ShowError(string.Format(
                _loc.Get("Bookmark_OpenFailed") ?? "Could not open bookmark: {0}", ex.Message));
        }
    }
}
