using System.IO;
using ParallelScope.Data;
using ParallelScope.Tests.TestSupport;
using ParallelScope.Utilities;

namespace ParallelScope.Tests.Data;

public class AppSettingsRepositoryTests
{
    [Fact]
    public void Load_ReturnsDefaultsWhenSettingsFileDoesNotExist()
    {
        using var temp = new TempDirectory();

        var settings = new AppSettingsRepository(temp.Path).Load();

        Assert.Empty(settings.RootPaths);
        Assert.Empty(settings.ExcludedPaths);
        Assert.Empty(settings.FavoritePaths);
        Assert.Empty(settings.FolderUsages);
        Assert.Equal(AppSettings.DefaultFullScanIntervalHours, settings.FullScanIntervalHours);
        Assert.False(settings.IsFlatFileViewEnabled);
        Assert.False(settings.CsvExportSizeInBytes);
        Assert.Null(settings.VisibleColumns);
        Assert.Null(settings.ColumnOrder);
        Assert.Null(settings.ColumnWidths);
        Assert.Null(settings.Theme);
        Assert.Null(settings.Language);
        Assert.Null(settings.VisibleTreeNodes);
        Assert.Null(settings.TreeNodeOrder);
    }

    [Fact]
    public void SaveAndLoad_RoundTripsEverySetting()
    {
        using var temp = new TempDirectory();
        var repository = new AppSettingsRepository(temp.Path);
        var saved = new AppSettings
        {
            RootPaths = { @"C:\Root", @"D:\Data" },
            ExcludedPaths = { @"C:\Root\Temp" },
            FullScanIntervalHours = 12,
            IsFlatFileViewEnabled = true,
            VisibleColumns = new List<string> { FileListColumns.Size, FileListColumns.Modified },
            ColumnOrder = new List<string> { FileListColumns.Name, FileListColumns.Size },
            VisibleTreeNodes = new List<string> { TreeNodes.Recent },
            TreeNodeOrder = new List<string> { TreeNodes.AllRoots, TreeNodes.Recent },
            ColumnWidths = new Dictionary<string, double> { [FileListColumns.Size] = 120.5 },
            CsvExportSizeInBytes = true,
            FavoritePaths = { @"C:\Root\Fav" },
            FolderUsages =
            {
                new FolderUsageEntry { Path = @"C:\Root\Fav", Count = 7, LastAccessedAt = new DateTime(2026, 5, 6, 7, 8, 9) }
            },
            Theme = nameof(AppThemeSetting.Dark),
            Language = nameof(AppLanguageSetting.Japanese),
            DeveloperUnlockKey = "unlock"
        };

        repository.Save(saved);
        var loaded = new AppSettingsRepository(temp.Path).Load();

        Assert.Equal(saved.RootPaths, loaded.RootPaths);
        Assert.Equal(saved.ExcludedPaths, loaded.ExcludedPaths);
        Assert.Equal(12, loaded.FullScanIntervalHours);
        Assert.True(loaded.IsFlatFileViewEnabled);
        Assert.Equal(saved.VisibleColumns, loaded.VisibleColumns);
        Assert.Equal(saved.ColumnOrder, loaded.ColumnOrder);
        Assert.Equal(saved.VisibleTreeNodes, loaded.VisibleTreeNodes);
        Assert.Equal(saved.TreeNodeOrder, loaded.TreeNodeOrder);
        Assert.Equal(120.5, loaded.ColumnWidths![FileListColumns.Size]);
        Assert.True(loaded.CsvExportSizeInBytes);
        Assert.Equal(saved.FavoritePaths, loaded.FavoritePaths);
        Assert.Equal(nameof(AppThemeSetting.Dark), loaded.Theme);
        Assert.Equal(nameof(AppLanguageSetting.Japanese), loaded.Language);
        Assert.Equal("unlock", loaded.DeveloperUnlockKey);

        var usage = Assert.Single(loaded.FolderUsages);
        Assert.Equal(@"C:\Root\Fav", usage.Path);
        Assert.Equal(7, usage.Count);
        Assert.Equal(new DateTime(2026, 5, 6, 7, 8, 9), usage.LastAccessedAt);
    }

    [Fact]
    public void Save_OverwritesPreviousContent()
    {
        using var temp = new TempDirectory();
        var repository = new AppSettingsRepository(temp.Path);

        repository.Save(new AppSettings { RootPaths = { @"C:\Old" } });
        repository.Save(new AppSettings { RootPaths = { @"C:\New" } });

        Assert.Equal(new[] { @"C:\New" }, repository.Load().RootPaths);
    }

    /// <summary>
    /// 書き出しは遅延させているが、読み出しは保留分を反映してから行うため、
    /// 別インスタンスからでも「書いた直後に読める」ことの確認。
    /// </summary>
    [Fact]
    public void Save_IsVisibleToTheNextLoadWithoutWaiting()
    {
        using var temp = new TempDirectory();

        new AppSettingsRepository(temp.Path).Save(new AppSettings { RootPaths = { @"C:\Saved" } });

        Assert.Equal(new[] { @"C:\Saved" }, new AppSettingsRepository(temp.Path).Load().RootPaths);
    }

    /// <summary>終了時のフラッシュで、遅延させていた内容がファイルへ書き切られることの確認。</summary>
    [Fact]
    public void Flush_WritesThePendingSettingsToTheFile()
    {
        using var temp = new TempDirectory();
        var repository = new AppSettingsRepository(temp.Path);
        var settingsPath = Path.Combine(temp.Path, "settings.json");

        repository.Save(new AppSettings { RootPaths = { @"C:\Flushed" } });
        repository.Flush();

        // JSONではパス区切りの \ がエスケープされて \\ になる
        Assert.Contains(@"C:\\Flushed", File.ReadAllText(settingsPath));
    }

    /// <summary>保存していない状態でのフラッシュは、設定ファイルを作らないことの確認。</summary>
    [Fact]
    public void Flush_WithoutPendingSettings_DoesNotCreateTheFile()
    {
        using var temp = new TempDirectory();

        new AppSettingsRepository(temp.Path).Flush();

        Assert.False(File.Exists(Path.Combine(temp.Path, "settings.json")));
    }

    [Fact]
    public void Load_FallsBackToDefaultsWhenFileContainsJsonNull()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(Path.Combine(temp.Path, "settings.json"), "null");

        var settings = new AppSettingsRepository(temp.Path).Load();

        Assert.Empty(settings.RootPaths);
    }

    [Fact]
    public void Load_KeepsDefaultsForPropertiesMissingFromAnOlderSettingsFile()
    {
        using var temp = new TempDirectory();
        // 旧バージョンが書いた、プロパティが少ない settings.json
        File.WriteAllText(Path.Combine(temp.Path, "settings.json"), """{ "RootPaths": ["C:\\Root"] }""");

        var settings = new AppSettingsRepository(temp.Path).Load();

        Assert.Equal(new[] { @"C:\Root" }, settings.RootPaths);
        Assert.Equal(AppSettings.DefaultFullScanIntervalHours, settings.FullScanIntervalHours);
        Assert.Null(settings.VisibleColumns);
        Assert.Null(settings.VisibleTreeNodes);
        // 更新前から使っている利用者のファイル一覧の見え方を変えないため、表示側に倒す
        Assert.True(settings.ShowHiddenItems);
        Assert.True(settings.ShowSystemItems);
    }

    [Fact]
    public void Load_KeepsTheOtherSettingsWhenOnePropertyHasTheWrongType()
    {
        using var temp = new TempDirectory();
        // Panes だけ型が合わない（配列であるべきところがオブジェクト）settings.json
        File.WriteAllText(Path.Combine(temp.Path, "settings.json"), """
            {
              "RootPaths": ["C:\\Root"],
              "FullScanIntervalHours": 12,
              "Theme": "Dark",
              "Panes": { "Tabs": [], "ActiveTabIndex": 0 }
            }
            """);

        var settings = new AppSettingsRepository(temp.Path).Load();

        // 壊れているのは Panes だけなので、他の設定は残る
        Assert.Equal(new[] { @"C:\Root" }, settings.RootPaths);
        Assert.Equal(12, settings.FullScanIntervalHours);
        Assert.Equal("Dark", settings.Theme);
        Assert.Null(settings.Panes);
    }

    [Fact]
    public void Load_ReturnsDefaultsAndKeepsACopyWhenTheFileIsNotValidJson()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "settings.json");
        File.WriteAllText(path, "{ これは JSON ではない");

        // 設定ファイルが壊れていても起動できるよう、読み込み失敗はデフォルト設定へフォールバックする
        var settings = new AppSettingsRepository(temp.Path).Load();

        Assert.Empty(settings.RootPaths);
        Assert.Equal(AppSettings.DefaultFullScanIntervalHours, settings.FullScanIntervalHours);
        // 原因を追えるよう、読めなかったファイルは退避しておく
        Assert.True(File.Exists(Path.Combine(temp.Path, "settings.broken.json")));
    }

    // 書き込みは一時ファイル経由で置き換える（途中で落ちても settings.json が途中で切れない）
    [Fact]
    public void Flush_ReplacesTheFileWithoutLeavingTheTemporaryFile()
    {
        using var temp = new TempDirectory();
        var repository = new AppSettingsRepository(temp.Path);

        repository.Save(new AppSettings { RootPaths = { @"C:\First" } });
        repository.Flush();
        repository.Save(new AppSettings { RootPaths = { @"C:\Second" } });
        repository.Flush();

        Assert.False(System.IO.File.Exists(temp.Combine("settings.json.tmp")));
        Assert.Equal(new[] { @"C:\Second" }, new AppSettingsRepository(temp.Path).Load().RootPaths);
    }

    // 終了時のFlushが書き込み中のものを待たずに戻ると、書き切る前にプロセスが落ちて最後の変更が失われる
    [Fact]
    public async Task FlushAndLoad_WaitForAWriteInProgress()
    {
        using var temp = new TempDirectory();
        using var writeStarted = new ManualResetEventSlim();
        using var releaseWrite = new ManualResetEventSlim();
        var repository = new AppSettingsRepository(temp.Path)
        {
            BeforeWrite = () =>
            {
                writeStarted.Set();
                releaseWrite.Wait(TimeSpan.FromSeconds(30));
            }
        };

        repository.Save(new AppSettings { RootPaths = { @"C:\InProgress" } });
        var writing = Task.Run(repository.Flush);
        Assert.True(writeStarted.Wait(TimeSpan.FromSeconds(30)));

        // 保留分は取り出し済みで、書き込みだけが残っている
        var flushing = Task.Run(new AppSettingsRepository(temp.Path).Flush);
        var loading = Task.Run(new AppSettingsRepository(temp.Path).Load);
        await Task.Delay(200);
        var returnedEarly = flushing.IsCompleted || loading.IsCompleted;

        releaseWrite.Set();
        await Task.WhenAll(writing, flushing, loading);

        Assert.False(returnedEarly);
        Assert.Equal(new[] { @"C:\InProgress" }, (await loading).RootPaths);
    }

    // 掴まれている間に既定値で上書きすると、読めなかっただけのルートフォルダ等がすべて失われる
    [Fact]
    public void Save_DoesNotOverwriteAFileThatCouldNotBeRead()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("settings.json");
        File.WriteAllText(path, """{ "RootPaths": ["C:\\Kept"] }""");
        var repository = new AppSettingsRepository(temp.Path);

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Empty(repository.Load().RootPaths);
        }

        Assert.True(repository.LoadFailed);
        repository.Save(new AppSettings());
        repository.Flush();

        // 読めるようになれば、元の設定のまま保存も再開する
        Assert.Equal(new[] { @"C:\Kept" }, repository.Load().RootPaths);
        Assert.False(repository.LoadFailed);
        repository.Save(new AppSettings { RootPaths = { @"C:\New" } });
        Assert.Equal(new[] { @"C:\New" }, repository.Load().RootPaths);
    }

    [Fact]
    public async Task Load_WaitsForAFileThatIsLockedOnlyBriefly()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("settings.json");
        File.WriteAllText(path, """{ "RootPaths": ["C:\\Kept"] }""");
        var repository = new AppSettingsRepository(temp.Path);

        Task<AppSettings> loading;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            loading = Task.Run(repository.Load);
            await Task.Delay(50);
        }

        Assert.Equal(new[] { @"C:\Kept" }, (await loading).RootPaths);
        Assert.False(repository.LoadFailed);
    }

    // 上限を超えた値は、そのままタイマーへ渡すと例外で起動できなくなる
    [Theory]
    [InlineData(0, AppSettings.DefaultFullScanIntervalHours)]
    [InlineData(-1, AppSettings.DefaultFullScanIntervalHours)]
    [InlineData(1, 1)]
    [InlineData(AppSettings.MaxFullScanIntervalHours, AppSettings.MaxFullScanIntervalHours)]
    [InlineData(AppSettings.MaxFullScanIntervalHours + 1, AppSettings.MaxFullScanIntervalHours)]
    [InlineData(int.MaxValue, AppSettings.MaxFullScanIntervalHours)]
    public void NormalizeFullScanIntervalHours_KeepsTheIntervalWithinWhatTheTimerAccepts(int hours, int expected)
    {
        var normalized = AppSettings.NormalizeFullScanIntervalHours(hours);

        Assert.Equal(expected, normalized);
        Assert.InRange(TimeSpan.FromHours(normalized).TotalMilliseconds, 1, int.MaxValue);
    }
}
