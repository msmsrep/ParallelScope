using ParallelScope.Data;
using ParallelScope.Tests.TestSupport;
using ParallelScope.ViewModels;

namespace ParallelScope.Tests.ViewModels;

/// <summary>
/// ボリュームごと見えない（切断中のNAS等）フォルダを、キャッシュの内容で開けることの確認。
/// 見えないボリュームの代わりに未割り当てのドライブ文字を使う。
/// </summary>
[Collection(SharedStateCollection.Name)]
public class OfflineVolumeTests : ShellTestBase
{
    private readonly string _offlineParent = Path.Combine(UnusedDrive.Root, "Share");
    private readonly string _offlineFolder;

    public OfflineVolumeTests()
    {
        _offlineFolder = Path.Combine(_offlineParent, "Cached");
        SettingsRepository.Save(new AppSettings { RootPaths = { NewTempDirectory().Path } });
        FileCacheRepository.ReplaceEntriesByParentPath(_offlineParent, new[] { CacheEntries.Folder(_offlineParent, "Cached") });
        FileCacheRepository.ReplaceEntriesByParentPath(_offlineFolder, new[] { CacheEntries.File(_offlineFolder, "a.txt") });
    }

    [Fact]
    public void CachedFolderOnAnUnreachableVolume_OpensFromTheCache()
    {
        var tab = CreateViewModel().ActiveTab;

        Assert.True(tab.LoadFiles(_offlineFolder));

        Assert.Equal(_offlineFolder, tab.CurrentPath);
        Wait.ForItemNames(tab, "a.txt");
    }

    // 復帰したボリュームを表示中のタブは読み直す（切断中はファイルシステムからの最新化を省いていたため）
    [Fact]
    public void RefreshAfterVolumeRestored_ReloadsTabsOnThatVolume()
    {
        var viewModel = CreateViewModel();
        var tab = viewModel.ActiveTab;
        tab.LoadFiles(_offlineFolder);
        Wait.ForItemNames(tab, "a.txt");

        FileCacheRepository.ReplaceEntriesByParentPath(_offlineFolder, new[]
        {
            CacheEntries.File(_offlineFolder, "a.txt"),
            CacheEntries.File(_offlineFolder, "b.txt")
        });
        viewModel.RefreshAfterVolumeRestored(UnusedDrive.Root);

        Wait.ForItemNames(tab, "a.txt", "b.txt");
    }

    // 切断中と分かった後の2回目でも、キャッシュに無いパスは開かない
    [Fact]
    public void UnknownFolderOnAnUnreachableVolume_IsRefusedEveryTime()
    {
        var tab = CreateViewModel().ActiveTab;
        var unknown = Path.Combine(_offlineParent, "Typo");

        Assert.False(tab.LoadFiles(unknown));
        Assert.False(tab.LoadFiles(unknown));
    }

    // 自身の行は無いが直下のエントリが載っているフォルダと、登録ルートの上のフォルダは開ける
    [Fact]
    public void ParentsOfCachedFoldersAndRoots_OpenOnAnUnreachableVolume()
    {
        var root = Path.Combine(UnusedDrive.Root, "Top", "Root");
        SettingsRepository.Save(new AppSettings { RootPaths = { NewTempDirectory().Path, root } });
        var tab = CreateViewModel().ActiveTab;

        Assert.True(tab.LoadFiles(_offlineParent));
        Assert.True(tab.LoadFiles(Path.Combine(UnusedDrive.Root, "Top")));
    }

    // 復元・開き直し・戻るは、キャッシュに無くても元の場所のまま開く（別の場所へ寄せると再接続しても戻らない）
    [Fact]
    public void PreviouslyOpenedFolder_IsKeptEvenWhenItIsNotCached()
    {
        var unknown = Path.Combine(_offlineParent, "NotCached");
        SettingsRepository.Save(new AppSettings
        {
            RootPaths = { NewTempDirectory().Path },
            Panes = new() { new PaneStateSettings { Tabs = { new TabStateSettings { Path = unknown } } } }
        });
        var viewModel = CreateViewModel();
        viewModel.SetPlusFeaturesEnabled(true);

        viewModel.RestorePanes(true);
        Assert.Equal(unknown, viewModel.ActiveTab.CurrentPath);

        var duplicated = viewModel.ActivePane.DuplicateTab(viewModel.ActiveTab);
        Assert.Equal(unknown, duplicated?.CurrentPath);

        Assert.True(viewModel.ActiveTab.LoadFiles(_offlineFolder));
        Assert.True(viewModel.ActiveTab.GoBack());
        Assert.Equal(unknown, viewModel.ActiveTab.CurrentPath);
    }
}
