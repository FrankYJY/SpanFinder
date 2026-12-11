using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Span.Models;
using Span.Services;

namespace Span.Views.Dialogs;

public sealed partial class BookmarkEditDialog : ContentDialog
{
    private sealed class ConnectionChoice
    {
        public string? Id { get; init; }
        public string Name { get; init; } = string.Empty;
        public override string ToString() => Name;
    }

    private readonly LocalizationService _loc;
    private readonly ConnectionManagerService _connections;
    private readonly LocationBookmark? _existing;
    private readonly string? _initialConnectionId;
    private readonly string? _initialLocalPath;
    private readonly string? _initialRemotePath;

    public LocationBookmark? ResultBookmark { get; private set; }

    public BookmarkEditDialog(
        ConnectionManagerService connections,
        LocationBookmark? existing = null,
        string? connectionId = null,
        string? localPath = null,
        string? remotePath = null)
    {
        _connections = connections;
        _existing = existing;
        _initialConnectionId = existing?.ConnectionId ?? connectionId;
        _initialLocalPath = existing?.LocalPath ?? localPath;
        _initialRemotePath = existing?.RemotePath ?? remotePath;

        _loc = (App.Current.Services.GetService(typeof(LocalizationService))
                as LocalizationService)!;
        this.InitializeComponent();

        Title = existing == null ? _loc.Get("Bookmark_Add") : _loc.Get("Bookmark_Edit");
        PrimaryButtonText = _loc.Get("Save");
        CloseButtonText = _loc.Get("Cancel");
        NameLabel.Text = _loc.Get("Name");
        ConnectionLabel.Text = _loc.Get("Bookmark_Connection");
        LocalLabel.Text = _loc.Get("Bookmark_LocalPath");
        RemoteLabel.Text = _loc.Get("Bookmark_RemotePath");
        BrowseLocalButton.Content = _loc.Get("Browse");
        SyncBrowsingCheck.Content = _loc.Get("Bookmark_SyncBrowsing");
        OpenAsRootCheck.Content = _loc.Get("Bookmark_OpenAsRoot");
        HintText.Text = _loc.Get("Bookmark_EditHint");

        PopulateConnections();
        NameBox.Text = existing?.Name ?? string.Empty;
        LocalBox.Text = _initialLocalPath ?? string.Empty;
        RemoteBox.Text = _initialRemotePath ?? string.Empty;
        SyncBrowsingCheck.IsChecked = existing?.SyncBrowsing ?? false;
        OpenAsRootCheck.IsChecked = existing?.OpenAsRoot ?? false;

        if (string.IsNullOrWhiteSpace(NameBox.Text))
            NameBox.Text = SuggestName();
    }

    private void PopulateConnections()
    {
        var choices = new List<ConnectionChoice>
        {
            new() { Id = null, Name = _loc.Get("Bookmark_Global") }
        };

        choices.AddRange(_connections.SavedConnections
            .OrderBy(c => c.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Select(c => new ConnectionChoice { Id = c.Id, Name = c.DisplayName }));

        ConnectionCombo.ItemsSource = choices;

        var selected = choices.FirstOrDefault(c =>
            string.Equals(c.Id, _initialConnectionId, StringComparison.OrdinalIgnoreCase))
            ?? choices[0];
        ConnectionCombo.SelectedItem = selected;
    }

    private string SuggestName()
    {
        if (!string.IsNullOrWhiteSpace(_initialRemotePath))
        {
            var name = GetLastSegment(_initialRemotePath);
            if (!string.IsNullOrWhiteSpace(name)) return name;
        }

        if (!string.IsNullOrWhiteSpace(_initialLocalPath))
        {
            var name = Path.GetFileName(_initialLocalPath.TrimEnd('\\', '/'));
            if (!string.IsNullOrWhiteSpace(name)) return name;
        }

        return _loc.Get("Bookmark_DefaultName");
    }

    private void OnBrowseLocalClick(object sender, RoutedEventArgs e)
        => _ = BrowseLocalAsync();

    private async Task BrowseLocalAsync()
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.ComputerFolder;
            picker.FileTypeFilter.Add("*");

            var window = ((App)App.Current).GetRegisteredWindows().FirstOrDefault();
            if (window == null) return;
            WinRT.Interop.InitializeWithWindow.Initialize(
                picker, WinRT.Interop.WindowNative.GetWindowHandle(window));

            var folder = await picker.PickSingleFolderAsync();
            if (folder != null)
                LocalBox.Text = folder.Path;
        }
        catch (Exception ex)
        {
            Helpers.DebugLogger.Log($"[BookmarkEditDialog] Folder picker failed: {ex.Message}");
        }
    }

    private static string? GetLastSegment(string path)
    {
        var trimmed = path.TrimEnd('/');
        int index = trimmed.LastIndexOf('/');
        return index >= 0 && index + 1 < trimmed.Length
            ? trimmed[(index + 1)..]
            : null;
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var name = NameBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            args.Cancel = true;
            NameBox.Focus(FocusState.Programmatic);
            return;
        }

        string? local = string.IsNullOrWhiteSpace(LocalBox.Text) ? null : LocalBox.Text.Trim();
        string? remote = string.IsNullOrWhiteSpace(RemoteBox.Text) ? null : RemoteBox.Text.Trim();

        var selected = ConnectionCombo.SelectedItem as ConnectionChoice;
        if (remote != null && !remote.Contains("://") &&
            !string.IsNullOrEmpty(selected?.Id))
        {
            var conn = _connections.SavedConnections.FirstOrDefault(c => c.Id == selected.Id);
            if (conn != null)
            {
                var remotePath = remote.StartsWith('/') ? remote : "/" + remote;
                var copy = new ConnectionInfo
                {
                    Protocol = conn.Protocol,
                    Host = conn.Host,
                    Port = conn.Port,
                    Username = conn.Username,
                    RemotePath = remotePath
                };
                remote = copy.Protocol == RemoteProtocol.SMB
                    ? conn.UncPath
                    : copy.ToUri();
            }
        }

        if (local == null && remote == null)
        {
            args.Cancel = true;
            LocalBox.Focus(FocusState.Programmatic);
            return;
        }

        var bookmark = _existing ?? new LocationBookmark();
        bookmark.Name = name;
        bookmark.ConnectionId = selected?.Id;
        bookmark.LocalPath = local;
        bookmark.RemotePath = remote;
        bookmark.SyncBrowsing = SyncBrowsingCheck.IsChecked == true;
        bookmark.OpenAsRoot = OpenAsRootCheck.IsChecked == true;
        if (_existing == null)
            bookmark.CreatedAt = DateTime.Now;

        ResultBookmark = bookmark;
    }
}
