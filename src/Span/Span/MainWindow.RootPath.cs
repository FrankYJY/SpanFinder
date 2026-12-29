using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Span.Models;
using Span.Services;

namespace Span;

public sealed partial class MainWindow
{
    /// <summary>
    /// 창 폭이 좁을 때 툴바의 보조 요소를 압축해 주소 표시줄에 최소한의 입력 폭을 보장한다.
    /// 150% DPI의 1440px 창(≈960 DIP)에서도 주소바가 180 DIP 이상 유지되도록 한다.
    /// </summary>
    private void UpdateUnifiedBarResponsiveLayout(double width)
    {
        if (width <= 0) return;

        bool compact = width < 1200;
        bool narrow = width < 1050;

        if (RootPathButtonText != null)
        {
            RootPathButtonText.Visibility = compact
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        if (SearchBox != null)
        {
            SearchBox.Width = narrow ? 110 : compact ? 150 : 220;
        }
    }

    internal void UpdateRootPathButtonState()
    {
        try
        {
            if (RootPathButton == null || RootPathButtonText == null)
                return;

            bool special = ViewModel.CurrentViewMode is
                ViewMode.Home or ViewMode.Settings or ViewMode.ActionLog or ViewMode.RecycleBin;

            var explorer = ViewModel.ActiveExplorer;
            if (special || explorer == null || string.IsNullOrWhiteSpace(explorer.RootPath))
            {
                RootPathButton.Visibility = Visibility.Collapsed;
                return;
            }

            RootPathButton.Visibility = Visibility.Visible;
            RootPathButtonText.Text = explorer.RootDisplayName;
            ToolTipService.SetToolTip(
                RootPathButton,
                string.Format(_loc.Get("Root_Current") ?? "Miller root: {0}", explorer.RootPath));
        }
        catch (Exception ex)
        {
            Helpers.DebugLogger.Log($"[RootPath] Update button failed: {ex.Message}");
        }
    }

    private void OnRootPathButtonClick(object sender, RoutedEventArgs e)
    {
        var explorer = ViewModel.ActiveExplorer;
        if (explorer == null || string.IsNullOrWhiteSpace(explorer.RootPath))
            return;

        var menu = new MenuFlyout();
        menu.Items.Add(new MenuFlyoutItem
        {
            Text = explorer.RootPath,
            IsEnabled = false
        });
        menu.Items.Add(new MenuFlyoutSeparator());

        menu.Items.Add(CreateRootMenuItem(
            _loc.Get("Root_GoToRoot") ?? "Go to this root",
            async () => await explorer.NavigateToPath(explorer.RootPath, explorer.RootPath)));

        menu.Items.Add(CreateRootMenuItem(
            _loc.Get("Root_GoAbove") ?? "Go to parent above root",
            async () => await explorer.NavigateUpAboveRootAsync()));

        menu.Items.Add(CreateRootMenuItem(
            _loc.Get("Root_SetCurrent") ?? "Use current folder as root",
            async () => await explorer.SetRootAsync(explorer.CurrentPath, navigateToRoot: false)));

        menu.Items.Add(CreateRootMenuItem(
            _loc.Get("Root_ResetDefault") ?? "Reset root to default",
            async () => await explorer.ResetRootToDefaultAsync()));

        menu.ShowAt(RootPathButton);
    }

    private MenuFlyoutItem CreateRootMenuItem(string text, Func<Task> action)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += async (s, args) =>
        {
            try
            {
                await action();
            }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[RootPath] Menu action failed: {ex.Message}");
                ViewModel.ShowError(ex.Message);
            }
            finally
            {
                UpdateRootPathButtonState();
            }
        };
        return item;
    }

    internal async Task SetFolderAsRootAsync(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;

        var explorer = ViewModel.ActiveExplorer;
        if (explorer == null) return;

        await explorer.SetRootAsync(folderPath);
        UpdateRootPathButtonState();
        ViewModel.ShowToast(string.Format(
            _loc.Get("Root_Set") ?? "Miller root set to {0}", folderPath));
    }

    internal void PerformSetFolderAsRoot(string folderPath)
        => _ = SetFolderAsRootAsync(folderPath);

    void Services.IContextMenuHost.PerformSetFolderAsRoot(string folderPath)
        => PerformSetFolderAsRoot(folderPath);

    internal void PerformOpenFolderInNewTabAsRoot(string folderPath)
        => OpenFolderInNewTab(folderPath, rootAtFolder: true);

    void Services.IContextMenuHost.PerformOpenFolderInNewTabAsRoot(string folderPath)
        => PerformOpenFolderInNewTabAsRoot(folderPath);

    private void OpenFolderInNewTab(string folderPath, bool rootAtFolder)
    {
        var root = new Models.FolderItem { Name = "PC", Path = "PC" };
        var explorer = new ViewModels.ExplorerViewModel(
            root, App.Current.Services.GetRequiredService<Services.FileSystemService>());
        var viewMode = ViewModel.CurrentViewMode;
        explorer.EnableAutoNavigation = viewMode == Models.ViewMode.MillerColumns;

        var header = System.IO.Path.GetFileName(folderPath.TrimEnd('\\', '/'));
        if (string.IsNullOrEmpty(header)) header = folderPath;

        var tab = new Models.TabItem
        {
            Header = header,
            Path = folderPath,
            RootPath = rootAtFolder ? folderPath : string.Empty,
            ViewMode = viewMode,
            IconSize = Models.ViewMode.IconMedium,
            Explorer = explorer
        };
        ViewModel.Tabs.Add(tab);

        CreateMillerPanelForTab(tab);
        if (tab.Explorer is ViewModels.ExplorerViewModel newExpl)
            newExpl.TabSwitchSuppressionTicks = Environment.TickCount64 + 500;
        SwitchMillerPanel(tab.Id);
        SwitchDetailsPanel(tab.Id, tab.ViewMode == Models.ViewMode.Details);
        SwitchListPanel(tab.Id, tab.ViewMode == Models.ViewMode.List);
        SwitchIconPanel(tab.Id, Helpers.ViewModeExtensions.IsIconMode(tab.ViewMode));

        ViewModel.SwitchToTab(ViewModel.Tabs.Count - 1);

        if (!ViewModel.IsSplitViewEnabled)
        {
            SplitterCol.Width = new GridLength(0);
            RightPaneCol.Width = new GridLength(0);
            UnsubscribeRightExplorerForAddressBar();
        }
        ViewModel.NotifySplitViewChanged();

        ResubscribeLeftExplorer();
        UpdateViewModeVisibility();
        UpdateToolbarButtonStates();
        SyncAddressBarControls(ViewModel.Explorer);
        FocusActiveView();
        CloseQuickLookWindow();

        _ = rootAtFolder
            ? explorer.NavigateToPath(folderPath, folderPath)
            : explorer.NavigateToPath(folderPath);
    }
}
