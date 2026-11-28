using Microsoft.UI.Xaml.Controls;
using Span.Services;
using Span.Services.FileOperations;
using Span.ViewModels;
using System;

namespace Span.Views.Dialogs;

/// <summary>
/// 파일 충돌 해결 대화상자.
/// 복사/이동 시 동일 이름 파일이 존재할 때 대체, 둘 다 유지, 건너뛰기
/// 옵션을 제공하며, 소스/대상 파일의 크기 및 수정일을 비교 표시한다.
/// "모든 충돌에 적용" 체크박스로 일괄 처리를 지원한다.
/// </summary>
public sealed partial class FileConflictDialog : ContentDialog
{
    public FileConflictDialogViewModel ViewModel { get; }

    private readonly LocalizationService _loc;

    private bool _isReplace;
    private bool _isKeepBoth = true;
    private bool _isSkip;

    public bool IsReplace
    {
        get => _isReplace;
        set
        {
            if (_isReplace != value)
            {
                _isReplace = value;
                if (value) ViewModel.SelectedResolution = ConflictResolution.Replace;
            }
        }
    }

    public bool IsKeepBoth
    {
        get => _isKeepBoth;
        set
        {
            if (_isKeepBoth != value)
            {
                _isKeepBoth = value;
                if (value) ViewModel.SelectedResolution = ConflictResolution.KeepBoth;
            }
        }
    }

    public bool IsSkip
    {
        get => _isSkip;
        set
        {
            if (_isSkip != value)
            {
                _isSkip = value;
                if (value) ViewModel.SelectedResolution = ConflictResolution.Skip;
            }
        }
    }

    public FileConflictDialog()
    {
        _loc = (App.Current.Services.GetService(typeof(LocalizationService)) as LocalizationService)!;
        ViewModel = new FileConflictDialogViewModel();
        this.InitializeComponent();
        this.Title = _loc.Get("FileAlreadyExists");
        this.PrimaryButtonText = _loc.Get("OK");
        this.CloseButtonText = _loc.Get("Cancel");
        LocalizeUI();
    }

    public FileConflictDialog(FileConflictDialogViewModel viewModel)
    {
        _loc = (App.Current.Services.GetService(typeof(LocalizationService)) as LocalizationService)!;
        ViewModel = viewModel;
        SyncRadioButtonsFromViewModel();
        this.InitializeComponent();
        this.Title = _loc.Get("FileAlreadyExists");
        this.PrimaryButtonText = _loc.Get("OK");
        this.CloseButtonText = _loc.Get("Cancel");
        LocalizeUI();
    }

    private void SyncRadioButtonsFromViewModel()
    {
        _isReplace = ViewModel.SelectedResolution == ConflictResolution.Replace;
        _isKeepBoth = ViewModel.SelectedResolution == ConflictResolution.KeepBoth;
        _isSkip = ViewModel.SelectedResolution == ConflictResolution.Skip;
    }

    private void LocalizeUI()
    {
        bool folderConflict = ViewModel.SourceIsDirectory || ViewModel.DestinationIsDirectory;

        Title = _loc.Get(folderConflict ? "FolderAlreadyExists" : "FileAlreadyExists");
        PrimaryButtonText = _loc.Get("OK");
        CloseButtonText = _loc.Get("Cancel");
        ConflictMessageRun.Text = _loc.Get(folderConflict ? "FolderConflictMessage" : "FileConflictMessage");
        SourceFileHeader.Text = _loc.Get(ViewModel.SourceIsDirectory ? "SourceFolder" : "SourceFile");
        ExistingFileHeader.Text = _loc.Get(ViewModel.DestinationIsDirectory ? "ExistingFolder" : "ExistingFile");
        SourceSizeLabel.Text = _loc.Get("FileSize");
        SourceModifiedLabel.Text = _loc.Get("FileModified");
        DestSizeLabel.Text = _loc.Get("FileSize");
        DestModifiedLabel.Text = _loc.Get("FileModified");
        ChooseActionText.Text = _loc.Get("ChooseAction");
        ReplaceText.Text = _loc.Get("ReplaceFile");
        ReplaceDesc.Text = _loc.Get("ReplaceFileDesc");
        KeepBothText.Text = _loc.Get("KeepBothFiles");
        KeepBothDesc.Text = _loc.Get("KeepBothFilesDesc");
        SkipText.Text = _loc.Get("SkipFile");
        SkipDesc.Text = _loc.Get("SkipFileDesc");
        ApplyToAllCheckbox.Content = _loc.Get("ApplyToAllConflicts");
        // 파일별 충돌 프롬프트에서는 사용자가 "모두 적용"을 선택/해제할 수 있다.
        // 기존 일괄 프롬프트(로컬 작업)는 엔진이 파일별 질문을 지원하지 않아 고정한다.
        ApplyToAllCheckbox.IsChecked = ViewModel.CanChooseApplyToAll
            ? ViewModel.ApplyToAll
            : true;
        ApplyToAllCheckbox.IsEnabled = ViewModel.CanChooseApplyToAll;
    }

    /// <summary>사용자가 이번 선택을 남은 모든 충돌에 적용하기로 했는지.</summary>
    public bool ApplyToAllChecked => ApplyToAllCheckbox.IsChecked == true;

    public string FormatItemSize(long bytes, bool isDirectory)
    {
        if (isDirectory)
            return _loc.Get("FileType_Folder") ?? "Folder";

        return FormatFileSize(bytes);
    }

    public string FormatFileSize(long bytes)
    {
        if (bytes < 0)
            return "—";
        if (bytes < 1024)
            return $"{bytes} B";
        if (bytes < 1024 * 1024)
            return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024)
            return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F1} GB";
    }

    public string FormatDateTime(DateTime dateTime)
    {
        if (dateTime == default || dateTime.Year < 1601)
            return "—";

        return dateTime.ToString("yyyy-MM-dd HH:mm:ss");
    }
}
