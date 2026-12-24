using ParallelScope.Data;
using ParallelScope.Tests.TestSupport;
using ParallelScope.Utilities;
using ParallelScope.ViewModels;

namespace ParallelScope.Tests.ViewModels;

/// <summary>ルートフォルダの登録が、除外設定と組み合わせても失われないことの確認。</summary>
[Collection(SharedStateCollection.Name)]
public class RootPathSettingsTests : ShellTestBase
{
    private readonly string _rootA;
    private readonly string _rootB;

    public RootPathSettingsTests()
    {
        _rootA = NewTempDirectory().Path;
        _rootB = NewTempDirectory().Path;
        SettingsRepository.Save(new AppSettings { RootPaths = { _rootA, _rootB } });
    }

    /// <summary>設定画面と同じく、いまの登録をそのまま書き戻しつつ除外だけを変えて保存する。</summary>
    private static void SaveFromSettingsDialog(MainWindowViewModel viewModel, params string[] excludedPaths)
    {
        viewModel.ApplySettings(
            viewModel.GetConfiguredRootPaths(),
            excludedPaths,
            viewModel.GetFullScanIntervalHours(),
            viewModel.GetVisibleColumns(),
            viewModel.GetColumnOrder(),
            viewModel.GetVisibleTreeNodes(),
            viewModel.GetTreeNodeOrder(),
            viewModel.GetShowHiddenItems(),
            viewModel.GetShowSystemItems());
    }

    [Fact]
    public void ExcludedRoot_StaysRegisteredWhenSettingsAreSavedAgain()
    {
        var viewModel = CreateViewModel();

        SaveFromSettingsDialog(viewModel, _rootB);
        Assert.Equal(new[] { _rootA }, viewModel.ActivePane.RootFolders.Select(x => x.Path));

        SaveFromSettingsDialog(viewModel, _rootB);
        Assert.Equal(new[] { _rootA, _rootB }, SettingsRepository.Load().RootPaths);

        SaveFromSettingsDialog(viewModel);
        Assert.Equal(new[] { _rootA, _rootB }, viewModel.ActivePane.RootFolders.Select(x => x.Path));
    }

    // アドレス欄からはルート外も開ける。ルートを変えていない保存で、そこから移してはいけない
    [Fact]
    public void SavingSettings_KeepsTabsThatWereOpenedOutsideTheRoots()
    {
        var outside = PathNormalizer.Normalize(NewTempDirectory().Path);
        var viewModel = CreateViewModel();
        Assert.True(viewModel.ActiveTab.LoadFiles(outside));

        SaveFromSettingsDialog(viewModel);

        Assert.Equal(outside, viewModel.ActiveTab.CurrentPath);
    }

    [Fact]
    public void RemovingARoot_MovesTabsUnderItToTheFirstRemainingRoot()
    {
        var viewModel = CreateViewModel();
        Assert.True(viewModel.ActiveTab.LoadFiles(_rootB));

        viewModel.ApplyRootPaths(new[] { _rootA });

        Assert.Equal(PathNormalizer.Normalize(_rootA), viewModel.ActiveTab.CurrentPath);
    }
}
