using System.Windows;
using System.Diagnostics;
using System.Windows.Input;
using System.Globalization;
using System.Windows.Threading;
using ParallelScope.Services;
using ParallelScope.Utilities;
using ParallelScope.ViewModels;
using ParallelScope.Views;

namespace ParallelScope;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;
    // Storeへの問い合わせは起動直後から裏で始めてある（StartupPreload）
    private readonly StoreLicenseService _storeLicenseService = StartupPreload.TakeStoreLicenseService();
    // 起動直後、購読状態の確定前に仮に使った状態（前回の起動で確定した状態）
    private readonly bool _isProvisionalPlusActive;

    public MainWindow()
    {
        InitializeComponent();

        // AppxManifest.xmlのバージョンをタイトルに付与する（取得できない場合は元のタイトルのまま）
        Title = BuildWindowTitleWithVersion(Title);

        _viewModel = new MainWindowViewModel();
        // 保存済みの言語・テーマは最初の描画前に適用する
        // （App.xamlのThemeMode="System"のままだと一瞬OSの配色で表示されてしまう）
        _viewModel.ApplySavedLanguage();
        AppTheme.Apply(_viewModel.GetTheme());
        _scheduledFullScanTimer = new DispatcherTimer();
        _scheduledFullScanTimer.Tick += ScheduledFullScanTimer_Tick;
        // フルスキャンの多重実行防止とキャンセル後の再実行は、ViewModel側と同じくコアレサーに任せる
        _fullScanCoalescer = new SingleFlightCoalescer<FullScanRequest>(RunFullScanAsync);
        DataContext = _viewModel;

        // ペインは列レイアウトの初期化にViewModelを必要とするため、ViewModelの生成後に組み立てる
        RebuildPaneLayout();

        // 購読状態の確定（Storeへの問い合わせ。パッケージ実行では1秒前後かかる）を待たずに、
        // 前回の起動で確定した状態で組み立てて一覧の読み込みを始める。食い違っていれば確定後に直す
        // （購読の開始・終了の直後だけ一瞬違う見た目になるが、許容している）
        _isProvisionalPlusActive = _viewModel.GetLastKnownPlusActive();
        _storeLicenseService.ApplyProvisionalState(_isProvisionalPlusActive);
        ApplyPlusFeatures(isLicenseConfirmed: false);

        Loaded += MainWindow_Loaded;
        Closed += MainWindow_Closed;
        // 自前タイトルバーの最大化時のはみ出し補正は、ウィンドウハンドルができてから仕掛ける
        SourceInitialized += MainWindow_SourceInitialized;
        // タブのショートカットは、アドレス欄・検索欄に入力中でも効かせたいのでウィンドウ側で拾う
        PreviewKeyDown += MainWindow_PreviewKeyDown;
        // 切断中だったNASが戻ったら、キャッシュだけで表示していた一覧を読み直す
        VolumeAvailabilityTracker.Shared.VolumeRestored += VolumeAvailabilityTracker_VolumeRestored;
    }

    // 確認用のスレッドから呼ばれるため、UIスレッドへ移してから反映する
    private void VolumeAvailabilityTracker_VolumeRestored(string volumeRoot)
    {
        Dispatcher.InvokeAsync(() => _viewModel.RefreshAfterVolumeRestored(volumeRoot));
    }

    // ウィンドウ表示後に自動フルスキャンを1回だけ実行し、以降は定期スキャンタイマーに切り替える
    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (_hasStartedAutomaticFullScan)
        {
            return;
        }

        _hasStartedAutomaticFullScan = true;

        // Plusの購読状態を確定させ、仮の状態（前回の起動時の状態）で組み立てた画面を直す。
        // settings.jsonに開発者キーが設定されていればStoreの購読状態に関わらずPlusを有効化する
        _storeLicenseService.ApplyDeveloperUnlockKey(_viewModel.GetDeveloperUnlockKey());
        await _storeLicenseService.RefreshLicenseAsync();

        var isActive = _storeLicenseService.IsPlusActive;
        if (_isProvisionalPlusActive && !isActive)
        {
            // 先回りして復元したタブ構成は、未購読の起動と同じ状態へ戻す（保存済みの構成には触れない）
            _viewModel.UndoPaneRestore();
        }

        ApplyPlusFeatures(isLicenseConfirmed: true);
        _viewModel.SetLastKnownPlusActive(isActive);

        RequestAutomaticFullScan();
        ConfigureScheduledFullScanTimer();

        if (_viewModel.IsSettingsLoadFailed)
        {
            // 黙っていると設定が消えたように見え、入力し直した内容も保存されないまま失われる
            MessageBox.Show(this, UiText.Get("Settings.LoadFailed"), UiText.Get("Dialog.Error"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ウィンドウクローズ時に定期スキャンタイマーを停止する
    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        try
        {
            // 列レイアウトは全ペイン共通の設定なので、最後に触ったペイン（操作対象）の値を保存する
            ActivePaneView.SaveFileListColumnLayout();
        }
        catch
        {
            // 設定ファイルが書けない状況でも終了処理は続行する
        }

        // 設定の書き出しは遅延させているため、終了前に保留分を書き切る
        _viewModel.FlushPendingSettings();

        _scheduledFullScanTimer.Stop();
        _scheduledFullScanTimer.Tick -= ScheduledFullScanTimer_Tick;
        PreviewKeyDown -= MainWindow_PreviewKeyDown;
        VolumeAvailabilityTracker.Shared.VolumeRestored -= VolumeAvailabilityTracker_VolumeRestored;

        foreach (var pane in _panes)
        {
            pane.Detach();
        }
    }

    // Plus機能（ツリーのお気に入り・最近・よく使うノード、一覧の表示列・列幅、CSV書き出し）を
    // 購読状態に合わせて出し分ける。確定前（仮の状態）の間は課金状況の表示だけ出さない
    private void ApplyPlusFeatures(bool isLicenseConfirmed = true)
    {
        var isActive = _storeLicenseService.IsPlusActive;

        _viewModel.SetPlusFeaturesEnabled(isActive);
        // 保存済みのタブ構成・分割状態は、購読が確認できた時点で1回だけ復元する
        _viewModel.RestorePanes(isActive);
        ApplySplitViewState();

        ExportCsvMenuItem.IsEnabled = isActive;
        SplitViewMenuItem.IsEnabled = isActive;
        SplitVerticalMenuItem.IsEnabled = isActive;
        SplitHorizontalMenuItem.IsEnabled = isActive;

        // 購読が切れた状態で分割したままにはしない（1画面＝未購読時の見た目に戻す）
        if (!isActive && _viewModel.IsSplitViewEnabled)
        {
            _viewModel.DisableSplitView();
            ApplySplitViewState();
        }

        foreach (var pane in _panes)
        {
            pane.SetTabsEnabled(isActive);
            pane.SetTreeCollapseEnabled(isActive);
            pane.ApplyFileListColumnVisibility();
            pane.ApplyFileListColumnLayout();
        }

        if (isLicenseConfirmed)
        {
            ApplyLicenseBadge();
        }
    }

    // タイトルバーのアプリ名の右へ課金状況を出す。
    // ライセンスの判定は起動後に確定するため、確定するまで（＝この呼び出しまで）は何も表示しない
    private void ApplyLicenseBadge()
    {
        var isLifetime = _storeLicenseService.IsLifetimeOwned;
        var isSubscription = _storeLicenseService.IsSubscriptionActive && !isLifetime;
        // 開発者キー等で解放されている場合は、月額・買い切りのどちらとも言えないため単に「Plus」と出す
        var isUnspecifiedPlus = _storeLicenseService.IsPlusActive && !isLifetime && !isSubscription;

        FreeLicenseTextBlock.Visibility = _storeLicenseService.IsPlusActive ? Visibility.Collapsed : Visibility.Visible;
        SubscriptionLicenseTextBlock.Visibility = isSubscription ? Visibility.Visible : Visibility.Collapsed;
        LifetimeLicenseTextBlock.Visibility = isLifetime ? Visibility.Visible : Visibility.Collapsed;
        PlusLicenseTextBlock.Visibility = isUnspecifiedPlus ? Visibility.Visible : Visibility.Collapsed;
        LicenseBadgeBorder.Visibility = Visibility.Visible;
    }

    // タブ・ペイン操作のキーボードショートカット（Plus機能のため、未購読の間はペイン側が受け付けない）
    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // F6は修飾キー無しでペインを切り替える（分割していなければ何もしない）
        if (e.Key == Key.F6 && Keyboard.Modifiers == ModifierKeys.None)
        {
            ActivateOtherPane();
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) || !Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            return;
        }

        var isShiftPressed = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var pane = ActivePaneView;

        switch (e.Key)
        {
            case Key.T when isShiftPressed:
                pane.ReopenClosedTab();
                break;
            case Key.T:
                pane.OpenNewTab();
                break;
            case Key.W:
                pane.CloseActiveTab();
                break;
            case Key.Tab:
                pane.ActivateAdjacentTab(!isShiftPressed);
                break;
            case >= Key.D1 and <= Key.D8:
                pane.ActivateTabAt(e.Key - Key.D1);
                break;
            case Key.D9:
                // ブラウザーと同じく、Ctrl+9 は位置ではなく末尾のタブ
                pane.ActivateLastTab();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    // "アプリ名" を "アプリ名 vX.Y.Z.W" に組み立てる。バージョンが取得できない場合は元のタイトルのまま返す
    private static string BuildWindowTitleWithVersion(string baseTitle)
    {
        var version = AppVersionProvider.GetVersion();
        return string.IsNullOrWhiteSpace(version) ? baseTitle : $"{baseTitle}  ver{version}";
    }

    // 設定画面を開き、保存された場合は設定を適用してタイマー・ツリー選択を再構成する
    private void OpenSettingsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        ShowSettingsDialog(startOnSubscriptionPage: false);
    }

    private void ShowSettingsDialog(bool startOnSubscriptionPage)
    {
        // 設定画面には最新の並び順を渡したいので、ヘッダーのドラッグで変わっている可能性のある
        // 現在の列レイアウトを先に確定させる
        ActivePaneView.SaveFileListColumnLayout();

        var dialog = new SettingsWindow(
            _viewModel.GetConfiguredRootPaths(),
            _viewModel.GetExcludedPaths(),
            _viewModel.GetFullScanIntervalHours(),
            _viewModel.GetVisibleColumns(),
            _viewModel.GetColumnOrder(),
            _viewModel.GetVisibleTreeNodes(),
            _viewModel.GetTreeNodeOrder(),
            _viewModel.GetTheme(),
            _viewModel.ApplyTheme,
            _viewModel.GetLanguage(),
            _viewModel.ApplyLanguage,
            _storeLicenseService,
            _viewModel.GetShowHiddenItems(),
            _viewModel.GetShowSystemItems(),
            _viewModel.GetNameIndexEnabled(),
            _viewModel.SetNameIndexEnabled,
            _viewModel.GetRegexSearchEnabled(),
            _viewModel.SetRegexSearchEnabled,
            startOnSubscriptionPage)
        {
            Owner = this
        };

        if (dialog.ShowDialog() != true)
        {
            // Cancelで閉じてもダイアログ内でPlusを購読した可能性があるため、Plus機能の表示は反映し直す
            ApplyPlusFeatures();
            return;
        }

        // 設定画面で並び順を変える前に、ヘッダーのドラッグで変わっている可能性のある現在の並び順を確定させる
        _viewModel.ApplySettings(
            dialog.ResultRootPaths,
            dialog.ResultExcludedPaths,
            dialog.ResultFullScanIntervalHours,
            dialog.ResultVisibleColumns,
            dialog.ResultColumnOrder,
            dialog.ResultVisibleTreeNodes,
            dialog.ResultTreeNodeOrder,
            dialog.ResultShowHiddenItems,
            dialog.ResultShowSystemItems);
        // 保存済み幅を消してから並び順・列幅を反映し直す（消し忘れると直後のApplyで元の幅に戻ってしまう）
        if (dialog.ShouldResetColumnWidths)
        {
            foreach (var pane in _panes)
            {
                pane.ResetFileListColumnWidths();
            }
        }

        ApplyPlusFeatures();
        ConfigureScheduledFullScanTimer();

        foreach (var pane in _panes)
        {
            pane.SyncTreeSelectionToCurrentPath();
        }

        if (dialog.ShouldRunFullScan)
        {
            RequestFullScanFromSettings();
        }
    }

    // 表示中のファイル一覧をCSVへ書き出す（対象は操作対象のペインの一覧）
    private async void ExportCsvMenuItem_Click(object sender, RoutedEventArgs e)
    {
        await ActivePaneView.ExportCsvAsync();
    }

    // 使い方ガイド（GitHub Pages）を既定のブラウザーで開く
    private void OpenUserGuideMenuItem_Click(object sender, RoutedEventArgs e)
    {
        // アプリの表示言語（CurrentUICultureはAppLanguage.Applyが設定済み）に合わせてページを選ぶ
        // （ページ側にも言語の切り替えリンクがあるため、外した場合も辿り着ける）
        var url = string.Equals(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, "ja", StringComparison.OrdinalIgnoreCase)
            ? "https://msmsrep.github.io/ParallelScope/guide.ja.html"
            : "https://msmsrep.github.io/ParallelScope/guide.html";

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(UiText.Format("UserGuide.OpenFailed", ex.Message), UiText.Get("UserGuide.Caption"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
