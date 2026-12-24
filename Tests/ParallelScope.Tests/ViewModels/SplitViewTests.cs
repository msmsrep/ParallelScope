using ParallelScope.Data;
using ParallelScope.Tests.TestSupport;
using ParallelScope.ViewModels;

namespace ParallelScope.Tests.ViewModels;

/// <summary>2画面（分割表示）でのペインの増減・操作対象の切り替え・タブのペイン間移動の確認。</summary>
[Collection(SharedStateCollection.Name)]
public class SplitViewTests : ShellTestBase
{
    private readonly TempDirectory _rootA;
    private readonly TempDirectory _rootB;

    public SplitViewTests()
    {
        _rootA = NewTempDirectory();
        _rootB = NewTempDirectory();
        SettingsRepository.Save(new AppSettings { RootPaths = { _rootA.Path, _rootB.Path } });
    }

    [Fact]
    public void NewViewModel_HasSingleActivePane()
    {
        var viewModel = CreateViewModel();

        Assert.Single(viewModel.Panes);
        Assert.False(viewModel.IsSplitViewEnabled);
        Assert.True(viewModel.ActivePane.IsActive);
        // 1画面のときはアクティブペインの枠線を出さない
        Assert.False(viewModel.ActivePane.ShowsActiveHighlight);
    }

    [Fact]
    public void EnableSplitView_AddsSecondPaneAtTheSameFolder()
    {
        var viewModel = CreateViewModel();
        var firstPane = viewModel.ActivePane;

        var secondPane = viewModel.EnableSplitView();

        Assert.Equal(2, viewModel.Panes.Count);
        Assert.True(viewModel.IsSplitViewEnabled);
        Assert.Equal(firstPane.ActiveTab.CurrentPath, secondPane.ActiveTab.CurrentPath);
        // 追加しただけでは操作対象は変わらない
        Assert.Same(firstPane, viewModel.ActivePane);
        Assert.True(firstPane.ShowsActiveHighlight);
        Assert.False(secondPane.ShowsActiveHighlight);
    }

    [Fact]
    public void EnableSplitView_FallsBackToTheFirstRootWhenTheCurrentFolderIsGone()
    {
        var removed = Directory.CreateDirectory(Path.Combine(_rootB.Path, "Removed")).FullName;
        var viewModel = CreateViewModel();
        Assert.True(viewModel.ActiveTab.NavigateTo(removed, true));
        Directory.Delete(removed);

        Assert.Equal(_rootA.Path, viewModel.EnableSplitView().ActiveTab.CurrentPath);
    }

    [Fact]
    public void EnableSplitView_GivesEachPaneItsOwnTree()
    {
        var viewModel = CreateViewModel();
        var firstPane = viewModel.ActivePane;

        var secondPane = viewModel.EnableSplitView();

        Assert.NotSame(firstPane.TreeRoots, secondPane.TreeRoots);
        Assert.NotSame(firstPane.AllRootsNode, secondPane.AllRootsNode);
        Assert.Equal(
            firstPane.RootFolders.Select(x => x.Path),
            secondPane.RootFolders.Select(x => x.Path));
    }

    [Fact]
    public void SetActivePane_SwitchesWhatTheShellShows()
    {
        var viewModel = CreateViewModel();
        var secondPane = viewModel.EnableSplitView();
        secondPane.ActiveTab.NavigateTo(_rootB.Path, false);

        viewModel.SetActivePane(secondPane);

        Assert.Same(secondPane, viewModel.ActivePane);
        Assert.Same(secondPane.ActiveTab, viewModel.ActiveTab);
        Assert.Equal(_rootB.Path, viewModel.CurrentPath);
        Assert.Same(secondPane.TreeRoots, viewModel.TreeRoots);
        Assert.False(viewModel.Panes[0].IsActive);
    }

    [Fact]
    public void GetOtherPane_ReturnsNullWhileNotSplit()
    {
        var viewModel = CreateViewModel();

        Assert.Null(viewModel.GetOtherPane(viewModel.ActivePane));

        var secondPane = viewModel.EnableSplitView();

        Assert.Same(secondPane, viewModel.GetOtherPane(viewModel.Panes[0]));
        Assert.Same(viewModel.Panes[0], viewModel.GetOtherPane(secondPane));
    }

    [Fact]
    public void DisableSplitView_MovesTabsIntoTheRemainingPane()
    {
        var viewModel = CreateViewModel();
        var firstPane = viewModel.ActivePane;
        var secondPane = viewModel.EnableSplitView();
        var movedTab = secondPane.OpenTab(_rootB.Path)!;

        viewModel.DisableSplitView();

        Assert.Single(viewModel.Panes);
        Assert.False(viewModel.IsSplitViewEnabled);
        Assert.Same(firstPane, viewModel.ActivePane);
        // 2つ目のペインのタブ（元から1つ＋追加した1つ）が末尾へ移っている
        Assert.Equal(3, firstPane.Tabs.Count);
        Assert.Contains(movedTab, firstPane.Tabs);
    }

    [Fact]
    public void DisableSplitView_ClosesTheOldestTabsThatDoNotFit()
    {
        var viewModel = CreateViewModel();
        var firstPane = viewModel.ActivePane;
        var secondPane = viewModel.EnableSplitView();

        while (firstPane.CanAddTab)
        {
            firstPane.OpenTab(_rootA.Path);
        }

        secondPane.OpenTab(_rootB.Path);
        firstPane.ActivateTabAt(0);
        var shownTab = firstPane.ActiveTab;
        var oldestHiddenTabs = firstPane.Tabs.Skip(1).Take(2).ToList();
        var movedTabs = secondPane.Tabs.ToList();

        viewModel.DisableSplitView();

        Assert.Equal(BrowserPaneViewModel.MaxTabCount, firstPane.Tabs.Count);
        // 閉じる側のタブは全部移り、残る側の古い（左の）タブから閉じる。表示中のタブは閉じない
        Assert.Equal(movedTabs, firstPane.Tabs.TakeLast(2));
        Assert.Same(shownTab, firstPane.ActiveTab);
        Assert.Same(shownTab, firstPane.Tabs[0]);
        Assert.DoesNotContain(firstPane.Tabs, oldestHiddenTabs.Contains);
        Assert.True(firstPane.CanReopenClosedTab);
    }

    [Fact]
    public void ClosePane_ClosesTheGivenPaneEvenWhenItIsTheActiveOne()
    {
        var viewModel = CreateViewModel();
        var firstPane = viewModel.ActivePane;
        var secondPane = viewModel.EnableSplitView();
        viewModel.SetActivePane(secondPane);

        viewModel.ClosePane(secondPane, moveTabs: true);

        Assert.Single(viewModel.Panes);
        Assert.False(viewModel.IsSplitViewEnabled);
        Assert.Same(firstPane, viewModel.ActivePane);
        // 閉じた側のタブは残る側の末尾へ移る
        Assert.Equal(2, firstPane.Tabs.Count);
    }

    [Fact]
    public void ClosePane_WithoutMovingTabs_DropsTheClosedPaneTabs()
    {
        var viewModel = CreateViewModel();
        var firstPane = viewModel.ActivePane;
        var secondPane = viewModel.EnableSplitView();
        var discardedTab = secondPane.ActiveTab;

        viewModel.ClosePane(secondPane, moveTabs: false);

        Assert.Single(viewModel.Panes);
        Assert.Single(firstPane.Tabs);
        Assert.DoesNotContain(discardedTab, firstPane.Tabs);
    }

    [Fact]
    public void ShowsTabCloseButton_IsOnForTheLastTabOnlyWhileSplit()
    {
        var viewModel = CreateViewModel();
        var firstPane = viewModel.ActivePane;

        // 1画面では最後の1つを閉じられないので✕も出さない
        Assert.False(firstPane.ShowsTabCloseButton);

        var secondPane = viewModel.EnableSplitView();

        // 2画面では最後の1つも閉じられる（そのペインごと畳む）
        Assert.True(firstPane.ShowsTabCloseButton);
        Assert.True(secondPane.ShowsTabCloseButton);

        viewModel.ClosePane(secondPane, moveTabs: false);

        Assert.False(firstPane.ShowsTabCloseButton);
    }

    [Fact]
    public void MoveTabToPane_MovesTheInstanceWithItsState()
    {
        var viewModel = CreateViewModel();
        var firstPane = viewModel.ActivePane;
        var secondPane = viewModel.EnableSplitView();
        var moved = firstPane.OpenTab(_rootB.Path)!;
        moved.IsFlatFileViewEnabled = true;

        Assert.True(viewModel.MoveTabToPane(moved, secondPane, 0));

        Assert.DoesNotContain(moved, firstPane.Tabs);
        Assert.Equal(0, secondPane.Tabs.IndexOf(moved));
        Assert.Same(moved, secondPane.ActiveTab);
        // 移動先が操作対象になる
        Assert.Same(secondPane, viewModel.ActivePane);
        Assert.True(moved.IsFlatFileViewEnabled);
        Assert.Equal(_rootB.Path, moved.CurrentPath);
    }

    [Fact]
    public void MoveTabToPane_KeepsTheLastTabInTheSourcePane()
    {
        var viewModel = CreateViewModel();
        var firstPane = viewModel.ActivePane;
        var secondPane = viewModel.EnableSplitView();
        var onlyTab = firstPane.ActiveTab;

        Assert.False(viewModel.MoveTabToPane(onlyTab, secondPane, 0));

        Assert.Single(firstPane.Tabs);
        Assert.Contains(onlyTab, firstPane.Tabs);
    }

    [Fact]
    public void MoveTabToPane_RefusesWhenTheTargetIsFull()
    {
        var viewModel = CreateViewModel();
        var firstPane = viewModel.ActivePane;
        var secondPane = viewModel.EnableSplitView();
        var moved = firstPane.OpenTab(_rootB.Path)!;

        while (secondPane.CanAddTab)
        {
            secondPane.OpenTab(_rootA.Path);
        }

        Assert.False(viewModel.MoveTabToPane(moved, secondPane, 0));
        Assert.Contains(moved, firstPane.Tabs);
    }

    [Fact]
    public void FindPaneOf_ReturnsThePaneHoldingTheTab()
    {
        var viewModel = CreateViewModel();
        var secondPane = viewModel.EnableSplitView();

        Assert.Same(viewModel.Panes[0], viewModel.FindPaneOf(viewModel.Panes[0].ActiveTab));
        Assert.Same(secondPane, viewModel.FindPaneOf(secondPane.ActiveTab));
    }

    [Fact]
    public void SetSplitRatio_IsClampedToAUsableRange()
    {
        var viewModel = CreateViewModel();

        viewModel.SetSplitRatio(0.01);
        Assert.Equal(0.1, viewModel.SplitRatio, 3);

        viewModel.SetSplitRatio(0.99);
        Assert.Equal(0.9, viewModel.SplitRatio, 3);

        viewModel.SetSplitRatio(double.NaN);
        Assert.Equal(0.9, viewModel.SplitRatio, 3);
    }

    [Fact]
    public void SetSplitOrientation_KeepsTheChosenDirection()
    {
        var viewModel = CreateViewModel();

        Assert.Equal(PaneSplitOrientation.Vertical, viewModel.SplitOrientation);

        viewModel.SetSplitOrientation(PaneSplitOrientation.Horizontal);

        Assert.Equal(PaneSplitOrientation.Horizontal, viewModel.SplitOrientation);
    }

    [Fact]
    public void RootPathChange_IsAppliedToEveryPaneTree()
    {
        var viewModel = CreateViewModel();
        var secondPane = viewModel.EnableSplitView();

        viewModel.ApplyRootPaths(new[] { _rootB.Path });

        Assert.Equal(new[] { _rootB.Path }, viewModel.Panes[0].RootFolders.Select(x => x.Path));
        Assert.Equal(new[] { _rootB.Path }, secondPane.RootFolders.Select(x => x.Path));
    }
}
