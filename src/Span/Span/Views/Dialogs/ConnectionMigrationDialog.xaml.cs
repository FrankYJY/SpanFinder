using System.Collections.ObjectModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Span.Models;
using Span.Services;
using Span.Services.ConnectionTransfer;

namespace Span.Views.Dialogs;

public sealed class TransferRow
{
    public required string SelectionKey { get; init; }
    public required string Name { get; init; }
    public required string Detail { get; init; }
    public required string Status { get; init; }
}

public sealed partial class ConnectionMigrationDialog : ContentDialog
{
    private sealed class FormatChoice
    {
        public string? Id { get; init; }
        public string Name { get; init; } = string.Empty;
        public override string ToString() => Name;
    }

    private sealed class ConflictChoice
    {
        public ImportConflictPolicy Policy { get; init; }
        public string Name { get; init; } = string.Empty;
        public override string ToString() => Name;
    }

    private readonly bool _exportMode;
    private readonly ConnectionManagerService _connections;
    private readonly ConnectionTransferService _transfer;
    private readonly LocalizationService _loc;
    private readonly ObservableCollection<TransferRow> _rows = new();
    private ImportPreview? _preview;

    public bool Completed { get; private set; }
    public string? CompletionMessage { get; private set; }

    public ConnectionMigrationDialog(
        ConnectionManagerService connections,
        bool exportMode)
    {
        _connections = connections;
        _exportMode = exportMode;
        _transfer = App.Current.Services.GetRequiredService<ConnectionTransferService>();
        _loc = (App.Current.Services.GetService(typeof(LocalizationService))
                as LocalizationService)!;

        this.InitializeComponent();
        Resources["ContentDialogMaxWidth"] = 960.0;
        Resources["ContentDialogMinWidth"] = 900.0;

        Title = exportMode
            ? (_loc.Get("Migration_ExportTitle") ?? "Export connections")
            : (_loc.Get("Migration_ImportTitle") ?? "Import connections");
        PrimaryButtonText = exportMode
            ? (_loc.Get("Export") ?? "Export")
            : (_loc.Get("Import") ?? "Import");
        CloseButtonText = _loc.Get("Cancel");

        BrowseFileButton.Content = exportMode
            ? (_loc.Get("SaveAs") ?? "Save as...")
            : (_loc.Get("Browse") ?? "Browse...");
        BrowseFolderButton.Content = _loc.Get("SelectFolder") ?? "Folder...";
        ScanButton.Content = _loc.Get("Migration_Scan") ?? "Scan this PC";
        PreviewButton.Content = _loc.Get("Preview") ?? "Preview";
        PassphraseLabel.Text = _loc.Get("Migration_Passphrase") ?? "Passphrase";
        ConflictLabel.Text = _loc.Get("Migration_ConflictPolicy") ?? "On conflict";
        BatchCredentialLabel.Text = _loc.Get("Migration_BatchCredential") ?? "Apply password to all";
        BatchCredentialHint.Text = _loc.Get("Migration_BatchCredentialHint") ?? "Optional; stored for imported hosts";
        SelectAllButton.Content = _loc.Get("SelectAll") ?? "Select all";
        SelectNoneButton.Content = _loc.Get("SelectNone") ?? "Select none";
        IncludePasswordsCheck.Content = _loc.Get("Migration_IncludePasswords") ?? "Include passwords";
        IncludeBookmarksCheck.Content = _loc.Get("Migration_IncludeBookmarks") ?? "Include bookmarks";
        IncludeBookmarksCheck.IsChecked = true;
        PathBox.PlaceholderText = _loc.Get("Migration_ChooseFile") ?? "Choose a file...";

        ImportOptions.Visibility = exportMode ? Visibility.Collapsed : Visibility.Visible;
        ExportOptions.Visibility = exportMode ? Visibility.Visible : Visibility.Collapsed;
        BrowseFolderButton.Visibility = exportMode ? Visibility.Collapsed : Visibility.Visible;
        PreviewButton.Visibility = exportMode ? Visibility.Collapsed : Visibility.Visible;
        ScanButton.Visibility = exportMode ? Visibility.Collapsed : Visibility.Visible;

        PopulateFormats();
        PopulateConflictPolicies();
        ItemsList.ItemsSource = _rows;
        UpdateSelectionText();

        if (exportMode)
            BuildExportRows();
    }

    private void PopulateFormats()
    {
        var choices = new List<FormatChoice>();
        if (!_exportMode)
            choices.Add(new FormatChoice { Id = null, Name = _loc.Get("Migration_AutoDetect") ?? "Auto-detect" });

        foreach (var adapter in _transfer.Adapters)
        {
            if (_exportMode ? adapter.CanExport : adapter.CanImport)
                choices.Add(new FormatChoice { Id = adapter.Id, Name = adapter.DisplayName });
        }

        FormatCombo.ItemsSource = choices;
        FormatCombo.SelectedIndex = 0;
    }

    private void PopulateConflictPolicies()
    {
        ConflictCombo.ItemsSource = new List<ConflictChoice>
        {
            new() { Policy = ImportConflictPolicy.Skip, Name = _loc.Get("Migration_ConflictSkip") ?? "Skip duplicates" },
            new() { Policy = ImportConflictPolicy.Overwrite, Name = _loc.Get("Migration_ConflictOverwrite") ?? "Overwrite" },
            new() { Policy = ImportConflictPolicy.KeepBoth, Name = _loc.Get("Migration_ConflictKeepBoth") ?? "Keep both" }
        };
        ConflictCombo.SelectedIndex = 0;
    }

    private void BuildExportRows()
    {
        _rows.Clear();
        var snapshots = _transfer.BuildTransferConnections(
            _connections.SavedConnections.Select(c => c.Id),
            includeBookmarks: true,
            includePasswords: false);

        foreach (var item in snapshots.OrderBy(i => i.Connection.DisplayName, StringComparer.CurrentCultureIgnoreCase))
        {
            var conn = item.Connection;
            _rows.Add(new TransferRow
            {
                SelectionKey = conn.Id,
                Name = conn.DisplayName,
                Detail = $"{conn.Protocol} · {conn.Host}:{conn.Port} · {conn.Username}" +
                         (string.IsNullOrWhiteSpace(item.GroupPath) ? "" : $" · {item.GroupPath}"),
                Status = item.Bookmarks.Count > 0
                    ? string.Format(_loc.Get("Migration_BookmarkCount") ?? "{0} bookmark(s)", item.Bookmarks.Count)
                    : string.Empty
            });
        }

        SelectAllRows();
        StatusText.Text = string.Format(
            _loc.Get("Migration_ReadyToExport") ?? "{0} connection(s) available.",
            _rows.Count);
    }

    private void OnFormatChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FormatCombo.SelectedItem is not FormatChoice choice) return;

        if (_exportMode && choice.Id != null)
        {
            var adapter = _transfer.FindAdapter(choice.Id);
            if (adapter != null)
            {
                string ext = adapter.DefaultExtension;
                if (string.IsNullOrWhiteSpace(PathBox.Text) ||
                    !PathBox.Text.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(PathBox.Text))
                        PathBox.Text = Path.ChangeExtension(PathBox.Text, ext);
                }
            }
        }

        StatusText.Text = choice.Id == null
            ? _loc.Get("Migration_AutoDetectHint") ?? "The format will be detected from the selected file."
            : string.Empty;
        UpdateExportPasswordNote();
    }

    private void OnIncludePasswordsChanged(object sender, RoutedEventArgs e)
        => UpdateExportPasswordNote();

    private void UpdateExportPasswordNote()
    {
        if (ExportPasswordNote == null) return;

        if (IncludePasswordsCheck.IsChecked != true)
        {
            ExportPasswordNote.Text = string.Empty;
            return;
        }

        var choice = FormatCombo.SelectedItem as FormatChoice;
        ExportPasswordNote.Text = choice?.Id == "span"
            ? (_loc.Get("Migration_PasswordEncryptedNote")
               ?? "Passwords will be encrypted with your passphrase.")
            : (_loc.Get("Migration_PasswordReversibleNote")
               ?? "This format stores passwords in a reversible form. Keep the file safe.");
    }

    private async void OnBrowseFileClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var window = ((App)App.Current).GetRegisteredWindows().FirstOrDefault();
            if (window == null) return;
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);

            if (_exportMode)
            {
                var picked = await PickExportFileAsync();
                if (picked != null)
                    PathBox.Text = picked;
            }
            else
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker();
                picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary;
                picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

                var file = await picker.PickSingleFileAsync();
                if (file != null)
                {
                    PathBox.Text = file.Path;
                    await LoadPreviewAsync();
                }
            }
        }
        catch (Exception ex)
        {
            Helpers.DebugLogger.Log($"[Migration] File picker failed: {ex.Message}");
            StatusText.Text = ex.Message;
        }
    }

    private async Task<string?> PickExportFileAsync()
    {
        var window = ((App)App.Current).GetRegisteredWindows().FirstOrDefault();
        if (window == null) return null;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);

        var picker = new Windows.Storage.Pickers.FileSavePicker();
        picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary;
        var choice = FormatCombo.SelectedItem as FormatChoice;
        var adapter = choice?.Id == null ? null : _transfer.FindAdapter(choice.Id);
        string ext = adapter?.DefaultExtension ?? ".spanx";
        picker.FileTypeChoices.Add(adapter?.DisplayName ?? "File", new[] { ext });
        picker.SuggestedFileName = "span-connections";
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

        var file = await picker.PickSaveFileAsync();
        return file?.Path;
    }

    private async void OnBrowseFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var window = ((App)App.Current).GetRegisteredWindows().FirstOrDefault();
            if (window == null) return;

            var picker = new Windows.Storage.Pickers.FolderPicker();
            picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary;
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(
                picker, WinRT.Interop.WindowNative.GetWindowHandle(window));

            var folder = await picker.PickSingleFolderAsync();
            if (folder == null) return;

            PathBox.Text = folder.Path;

            // A directory is only meaningful for Xftp's Sessions folder.
            var xftp = _transfer.FindAdapter("xftp");
            if (xftp != null)
            {
                var choices = (FormatCombo.ItemsSource as IEnumerable<FormatChoice>)?.ToList() ?? new();
                var target = choices.FirstOrDefault(c => c.Id == "xftp");
                if (target != null) FormatCombo.SelectedItem = target;
            }

            await LoadPreviewAsync();
        }
        catch (Exception ex)
        {
            Helpers.DebugLogger.Log($"[Migration] Folder picker failed: {ex.Message}");
            StatusText.Text = ex.Message;
        }
    }

    private void OnPreviewClick(object sender, RoutedEventArgs e)
        => _ = LoadPreviewAsync();

    private sealed record DetectedSource(string DisplayName, string Path, string FormatId);

    private void OnScanClick(object sender, RoutedEventArgs e)
    {
        var sources = DetectInstalledSources();
        if (sources.Count == 0)
        {
            StatusText.Text = _loc.Get("Migration_NoInstalledClients")
                ?? "No installed client configurations were found.";
            return;
        }

        var flyout = new MenuFlyout();
        foreach (var source in sources)
        {
            var item = new MenuFlyoutItem
            {
                Text = source.DisplayName,
                Tag = source
            };
            item.Click += async (s, args) =>
            {
                if (s is MenuFlyoutItem { Tag: DetectedSource detected })
                {
                    PathBox.Text = detected.Path;
                    SelectFormat(detected.FormatId);
                    await LoadPreviewAsync();
                }
            };
            flyout.Items.Add(item);
        }

        flyout.ShowAt(ScanButton);
        StatusText.Text = string.Format(
            _loc.Get("Migration_DetectedSources") ?? "{0} installed source(s) found.",
            sources.Count);
    }

    private void SelectFormat(string formatId)
    {
        if (FormatCombo.ItemsSource is not IEnumerable<FormatChoice> choices) return;
        var choice = choices.FirstOrDefault(c => c.Id == formatId);
        if (choice != null)
            FormatCombo.SelectedItem = choice;
    }

    private static List<DetectedSource> DetectInstalledSources()
    {
        var result = new List<DetectedSource>();

        try
        {
            var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

            // Xftp session folders (newest version first).
            var netSarang = Path.Combine(documents, "NetSarang Computer");
            if (Directory.Exists(netSarang))
            {
                foreach (var dir in Directory.EnumerateDirectories(netSarang)
                             .OrderByDescending(d => d))
                {
                    var sessions = Path.Combine(dir, "Xftp", "Sessions");
                    if (Directory.Exists(sessions) &&
                        Directory.EnumerateFiles(sessions, "*.xfp", SearchOption.AllDirectories).Any())
                    {
                        result.Add(new DetectedSource("Xftp (Sessions folder)", sessions, "xftp"));
                        break;
                    }
                }
            }

            var oldXftp = Path.Combine(appData, "NetSarang", "Xftp", "Sessions");
            if (Directory.Exists(oldXftp) &&
                Directory.EnumerateFiles(oldXftp, "*.xfp", SearchOption.AllDirectories).Any())
            {
                result.Add(new DetectedSource("Xftp (legacy Sessions folder)", oldXftp, "xftp"));
            }

            AddIfExists(result, "MobaXterm",
                Path.Combine(appData, "MobaXterm", "MobaXterm.ini"), "mobaxterm");
            AddIfExists(result, "MobaXterm",
                Path.Combine(documents, "MobaXterm", "MobaXterm.ini"), "mobaxterm");

            AddIfExists(result, "FileZilla sites",
                Path.Combine(appData, "FileZilla", "sitemanager.xml"), "filezilla");

            AddIfExists(result, "WinSCP",
                Path.Combine(appData, "WinSCP.ini"), "winscp");
            AddIfExists(result, "WinSCP",
                Path.Combine(localAppData, "WinSCP.ini"), "winscp");

            var putty = ExportPuTTYSessions();
            if (putty != null)
                result.Add(new DetectedSource("PuTTY (registry export)", putty, "putty"));

            AddIfExists(result, "mRemoteNG",
                Path.Combine(appData, "mRemoteNG", "confCons.xml"), "mremoteng");
            AddIfExists(result, "OpenSSH config",
                Path.Combine(user, ".ssh", "config"), "openssh");
        }
        catch (Exception ex)
        {
            Helpers.DebugLogger.Log($"[Migration] Detection failed: {ex.Message}");
        }

        return result;
    }

    private static void AddIfExists(
        List<DetectedSource> result,
        string displayName,
        string path,
        string formatId)
    {
        if (File.Exists(path))
            result.Add(new DetectedSource(displayName, path, formatId));
    }

    private static string? ExportPuTTYSessions()
    {
        try
        {
            const string key = @"HKCU\Software\SimonTatham\PuTTY\Sessions";
            var path = Path.Combine(Path.GetTempPath(), "span-putty-sessions.reg");
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "reg.exe",
                Arguments = $"export \"{key}\" \"{path}\" /y",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = System.Diagnostics.Process.Start(psi);
            process?.WaitForExit(3000);
            return process?.ExitCode == 0 && File.Exists(path) ? path : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<bool> LoadPreviewAsync()
    {
        if (string.IsNullOrWhiteSpace(PathBox.Text))
        {
            StatusText.Text = _loc.Get("Migration_ChooseFile") ?? "Choose a file first.";
            return false;
        }

        try
        {
            StatusText.Text = _loc.Get("Migration_Loading") ?? "Reading...";
            var choice = FormatCombo.SelectedItem as FormatChoice;
            _preview = await _transfer.ImportAsync(
                PathBox.Text,
                choice?.Id,
                string.IsNullOrEmpty(PassphraseBox.Password) ? null : PassphraseBox.Password);

            _rows.Clear();
            foreach (var item in _preview.Connections.OrderBy(
                         c => c.Connection.DisplayName, StringComparer.CurrentCultureIgnoreCase))
            {
                var conn = item.Connection;
                string detail = $"{conn.Protocol} · {conn.Host}:{conn.Port} · {conn.Username}" +
                                (string.IsNullOrWhiteSpace(item.GroupPath) ? "" : $" · {item.GroupPath}");
                string status = item.Warnings.Count > 0
                    ? string.Join("; ", item.Warnings)
                    : (item.Bookmarks.Count > 0
                        ? string.Format(_loc.Get("Migration_BookmarkCount") ?? "{0} bookmark(s)", item.Bookmarks.Count)
                        : string.Empty);

                _rows.Add(new TransferRow
                {
                    SelectionKey = conn.Id,
                    Name = conn.DisplayName,
                    Detail = detail,
                    Status = status
                });
            }

            SelectAllRows();
            StatusText.Text = string.Format(
                _loc.Get("Migration_Detected") ?? "Detected {0} connection(s).",
                _rows.Count);
            if (_preview.Warnings.Count > 0)
                StatusText.Text += " " + string.Join(" ", _preview.Warnings);

            return true;
        }
        catch (Exception ex) when (ex.Message == "PassphraseRequired")
        {
            StatusText.Text = _loc.Get("Migration_PassphraseRequired")
                ?? "This package is encrypted. Enter the passphrase and click Preview.";
            return false;
        }
        catch (Exception ex) when (ex.Message == "WrongPassphrase")
        {
            StatusText.Text = _loc.Get("Migration_WrongPassphrase")
                ?? "The passphrase is incorrect.";
            return false;
        }
        catch (Exception ex)
        {
            _preview = null;
            _rows.Clear();
            StatusText.Text = ex.Message;
            Helpers.DebugLogger.Log($"[Migration] Import preview failed: {ex.Message}");
            return false;
        }
    }

    private void OnSelectAllClick(object sender, RoutedEventArgs e)
        => SelectAllRows();

    private void OnSelectNoneClick(object sender, RoutedEventArgs e)
    {
        ItemsList.SelectedItems.Clear();
        UpdateSelectionText();
    }

    private void SelectAllRows()
    {
        ItemsList.SelectedItems.Clear();
        foreach (var row in _rows)
            ItemsList.SelectedItems.Add(row);
        UpdateSelectionText();
    }

    private void OnItemsSelectionChanged(object sender, SelectionChangedEventArgs e)
        => UpdateSelectionText();

    private void UpdateSelectionText()
    {
        SelectionCountText.Text = string.Format(
            _loc.Get("Migration_SelectedCount") ?? "{0} selected",
            ItemsList.SelectedItems.Count);
    }

    private async void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            if (_exportMode)
            {
                bool ok = await ExportAsync();
                args.Cancel = !ok;
                if (ok)
                {
                    Completed = true;
                }
                return;
            }

            bool imported = await ImportAsync();
            args.Cancel = !imported;
            if (imported)
            {
                Completed = true;
            }
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async Task<bool> ImportAsync()
    {
        if (_preview == null && !await LoadPreviewAsync())
            return false;

        if (_preview == null) return false;

        var selected = ItemsList.SelectedItems
            .OfType<TransferRow>()
            .Select(r => r.SelectionKey)
            .ToList();

        if (selected.Count == 0)
        {
            StatusText.Text = _loc.Get("Migration_NoSelection") ?? "Select at least one connection.";
            return false;
        }

        try
        {
            var policy = (ConflictCombo.SelectedItem as ConflictChoice)?.Policy
                         ?? ImportConflictPolicy.Skip;
            var result = await _transfer.ApplyImportAsync(
                _preview, selected,
                new TransferImportOptions
                {
                    ConflictPolicy = policy,
                    CredentialOverride = string.IsNullOrEmpty(BatchCredentialBox.Password)
                        ? null
                        : BatchCredentialBox.Password
                });

            CompletionMessage = string.Format(
                _loc.Get("Migration_ImportComplete") ?? "Imported {0}, updated {1}, skipped {2}.",
                result.Added, result.Updated, result.Skipped);
            Helpers.DebugLogger.Log(
                $"[Migration] Import complete: added={result.Added}, updated={result.Updated}, " +
                $"skipped={result.Skipped}, bookmarks={result.BookmarksAdded}");
            return true;
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
            Helpers.DebugLogger.Log($"[Migration] Import failed: {ex.Message}");
            return false;
        }
    }

    private async Task<bool> ExportAsync()
    {
        var selected = ItemsList.SelectedItems
            .OfType<TransferRow>()
            .Select(r => r.SelectionKey)
            .ToList();

        if (selected.Count == 0)
        {
            StatusText.Text = _loc.Get("Migration_NoSelection") ?? "Select at least one connection.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(PathBox.Text))
        {
            var picked = await PickExportFileAsync();
            if (string.IsNullOrWhiteSpace(picked))
                return false;
            PathBox.Text = picked;
        }

        var choice = FormatCombo.SelectedItem as FormatChoice;
        if (choice?.Id == null)
        {
            StatusText.Text = _loc.Get("Migration_ChooseFormat") ?? "Choose an export format.";
            return false;
        }

        bool includePasswords = IncludePasswordsCheck.IsChecked == true;
        bool includeBookmarks = IncludeBookmarksCheck.IsChecked == true;
        string? passphrase = string.IsNullOrEmpty(PassphraseBox.Password)
            ? null
            : PassphraseBox.Password;

        if (includePasswords && choice.Id == "span" && string.IsNullOrEmpty(passphrase))
        {
            StatusText.Text = _loc.Get("Migration_PassphraseRequired")
                ?? "Enter a passphrase to include passwords.";
            return false;
        }

        try
        {
            await _transfer.ExportAsync(
                PathBox.Text,
                choice.Id,
                selected,
                new TransferExportOptions
                {
                    IncludePasswords = includePasswords,
                    IncludeBookmarks = includeBookmarks,
                    Passphrase = passphrase
                });

            CompletionMessage = string.Format(
                _loc.Get("Migration_ExportComplete") ?? "Exported {0} connection(s).",
                selected.Count);
            return true;
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
            Helpers.DebugLogger.Log($"[Migration] Export failed: {ex.Message}");
            return false;
        }
    }
}
