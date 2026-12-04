using ParallelScope.Data;
using ParallelScope.Tests.TestSupport;
using ParallelScope.Utilities;

namespace ParallelScope.Tests.Data;

/// <summary>
/// ファイル名索引（Plus機能）の検証。要件は「キャッシュDBへの検索と同じ結果を返すこと」なので、
/// 各ケースで <see cref="FileCacheRepository.EnumerateSearchEntriesUnderPath"/> と突き合わせる。
/// </summary>
public class FileNameIndexTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FileCacheRepository _repository;
    private readonly FileNameIndex _index;

    public FileNameIndexTests()
    {
        _repository = new FileCacheRepository(_temp.Path);
        _index = new FileNameIndex(_repository);
    }

    public void Dispose()
    {
        _repository.ReleasePooledConnections();
        _temp.Dispose();
    }

    private static CachedFileSystemEntry File(string parentPath, string name) => CacheEntries.File(parentPath, name);

    private static CachedFileSystemEntry Folder(string parentPath, string name) => CacheEntries.Folder(parentPath, name);

    private void SeedTree()
    {
        _repository.ReplaceEntriesByParentPath(@"C:\Root", new[]
        {
            Folder(@"C:\Root", "Reports"),
            File(@"C:\Root", "readme.txt")
        });
        _repository.ReplaceEntriesByParentPath(@"C:\Root\Reports", new[]
        {
            File(@"C:\Root\Reports", "report2026.xlsx"),
            File(@"C:\Root\Reports", "notes.txt")
        });
        // 名前の頭が同じだけの別ルート（検索範囲に混ざってはいけない）
        _repository.ReplaceEntriesByParentPath(@"C:\RootOther", new[] { File(@"C:\RootOther", "readme.txt") });
    }

    /// <summary>従来どおりの部分一致で検索する照合器。</summary>
    private static NameSearchPattern Substring(string query) => NameSearchPattern.Create(query, useRegex: false);

    /// <summary>索引での検索が、キャッシュDBへの検索と同じ内容・同じ並びになることを確かめる。</summary>
    private void AssertMatchesDatabaseSearch(string rootPath, string query)
    {
        var pattern = Substring(query);
        var expected = _repository.EnumerateSearchEntriesUnderPath(rootPath, pattern).ToList();
        var actual = _index.SearchUnderPath(rootPath, pattern);

        Assert.NotNull(actual);
        Assert.Equal(
            expected.Select(x => x.FullPath),
            actual!.Select(x => x.FullPath));
    }

    [Fact]
    public void SearchUnderPath_ReturnsNullBeforeTheIndexIsBuilt()
    {
        SeedTree();

        Assert.False(_index.IsReady);
        Assert.Null(_index.SearchUnderPath(@"C:\Root", Substring("readme")));
    }

    [Theory]
    [InlineData("readme")]   // 起点の直下にあるファイル
    [InlineData("report")]   // 配下のフォルダとその中のファイル
    [InlineData("txt")]      // 複数階層にまたがる一致
    [InlineData("READme")]   // ASCIIの大文字小文字は無視する
    [InlineData("nothing")]  // 一致なし
    public void SearchUnderPath_MatchesTheDatabaseSearch(string query)
    {
        SeedTree();
        _index.Build();

        AssertMatchesDatabaseSearch(@"C:\Root", query);
    }

    // 索引は表示順（フォルダが先、次に名前の昇順）に並べて持ち、結果を上から順に流す。
    // キャッシュDBへの検索と並びが食い違うと、索引の有効・無効で一覧の順番が変わってしまう
    [Fact]
    public void SearchUnderPath_ReturnsTheSameOrderAsTheDatabaseSearch()
    {
        _repository.ReplaceEntriesByParentPath(@"C:\Root", new[]
        {
            File(@"C:\Root", "beta.txt"),
            File(@"C:\Root", "Alpha.txt"),
            File(@"C:\Root", "ALPHA2.txt"),
            File(@"C:\Root", "alpha1.txt"),
            Folder(@"C:\Root", "zeta"),
            Folder(@"C:\Root", "Alpha")
        });
        _index.Build();

        var expected = _repository.EnumerateSearchEntriesUnderPath(@"C:\Root", Substring("a")).Select(x => x.Name).ToList();
        var actual = _index.SearchUnderPath(@"C:\Root", Substring("a"))!.Select(x => x.Name).ToList();

        // フォルダが先に来ていること（並びが一致していれば、その中身も同じ規則で並んでいる）
        Assert.Equal(new[] { "Alpha", "zeta" }, actual.Take(2));
        Assert.Equal(expected, actual);
    }

    /// <summary>
    /// 索引の配列は事前に数えた見積もりで確保するが、SQLiteのlength()はコードポイント単位のため
    /// サロゲートペア（絵文字など）を含む名前があると見積もりが足りなくなる。
    /// その場合でも取りこぼさずに広げられることの確認。
    /// </summary>
    [Fact]
    public void Build_HandlesNamesLongerThanTheSizeHint()
    {
        _repository.ReplaceEntriesByParentPath(@"C:\Root", new[]
        {
            File(@"C:\Root", "😀😀😀 surrogate.txt"),
            File(@"C:\Root", "plain.txt")
        });

        _index.Build();

        AssertMatchesDatabaseSearch(@"C:\Root", "surrogate");
        AssertMatchesDatabaseSearch(@"C:\Root", "txt");
    }

    [Fact]
    public void SearchUnderPath_ExcludesSiblingsWithTheSameNamePrefix()
    {
        SeedTree();
        _index.Build();

        var hits = _index.SearchUnderPath(@"C:\Root", Substring("readme"));

        // C:\RootOther\readme.txt は検索範囲の外
        Assert.NotNull(hits);
        Assert.Equal(new[] { @"C:\Root\readme.txt" }, hits!.Select(x => x.FullPath));
    }

    // 正規表現でも索引とキャッシュDBで同じ結果・同じ並びにならなければならない
    // （索引は大文字へ寄せた名前しか持たないため、畳み方がずれると食い違う）
    [Theory]
    [InlineData(@"^report\d+\.xlsx$")]
    [InlineData(@"\.txt$")]
    [InlineData("^READ")]
    [InlineData("e")]
    public void SearchUnderPath_MatchesTheDatabaseSearchForRegularExpressions(string query)
    {
        SeedTree();
        _index.Build();

        var pattern = NameSearchPattern.Create(query, useRegex: true);
        var expected = _repository.EnumerateSearchEntriesUnderPath(@"C:\Root", pattern).ToList();
        var actual = _index.SearchUnderPath(@"C:\Root", pattern);

        Assert.NotNull(actual);
        Assert.NotEmpty(expected);
        Assert.Equal(expected.Select(x => x.FullPath), actual!.Select(x => x.FullPath));
    }

    [Fact]
    public void SearchUnderPath_SearchesOnlyUnderTheGivenSubFolder()
    {
        SeedTree();
        _index.Build();

        AssertMatchesDatabaseSearch(@"C:\Root\Reports", "txt");
    }

    // 索引はキャッシュDBのある時点の写しなので、その後に変わったフォルダはDBから引き直して混ぜる
    [Fact]
    public void SearchUnderPath_ReflectsFoldersChangedAfterTheIndexWasBuilt()
    {
        SeedTree();
        _index.Build();

        _repository.ReplaceEntriesByParentPath(@"C:\Root\Reports", new[]
        {
            File(@"C:\Root\Reports", "report2026.xlsx"),
            File(@"C:\Root\Reports", "report2027.xlsx")
        });
        _index.MarkParentChanged(@"C:\Root\Reports");

        // 消えた notes.txt は出ず、増えた report2027.xlsx は出る
        AssertMatchesDatabaseSearch(@"C:\Root", "report");
        AssertMatchesDatabaseSearch(@"C:\Root", "txt");
    }

    [Fact]
    public void MarkParentChanged_DropsTheIndexWhenTooManyFoldersChanged()
    {
        SeedTree();
        _index.Build();
        Assert.True(_index.IsReady);

        // 引き直す本数が増えすぎたら索引をやめる（次のスキャンで作り直される）
        for (var i = 0; i < 300; i++)
        {
            _index.MarkParentChanged($@"C:\Root\Changed{i}");
        }

        Assert.False(_index.IsReady);
        Assert.Null(_index.SearchUnderPath(@"C:\Root", Substring("readme")));
    }

    // 使う状態かを確かめてから組み立てを始めるまでの間に無効化（Clear）が割り込むと、組み立て側はそれを知らない。
    // 差し替えの直前に確かめ直し、使わない状態なら出来上がりを捨てる
    [Fact]
    public void Build_DiscardsTheResultWhenItShouldNoLongerBePublished()
    {
        SeedTree();

        Assert.False(_index.Build(shouldPublish: () => false));
        Assert.False(_index.IsReady);

        Assert.True(_index.Build(shouldPublish: () => true));
        Assert.True(_index.IsReady);
    }

    [Fact]
    public void Clear_MakesTheIndexUnusableSoSearchFallsBackToTheDatabase()
    {
        SeedTree();
        _index.Build();
        Assert.True(_index.IsReady);

        _index.Clear();

        Assert.False(_index.IsReady);
        Assert.Null(_index.SearchUnderPath(@"C:\Root", Substring("readme")));
    }

    [Fact]
    public void Build_ReplacesTheSnapshotAndForgetsChangedFolders()
    {
        SeedTree();
        _index.Build();
        _index.MarkParentChanged(@"C:\Root\Reports");

        _repository.ReplaceEntriesByParentPath(@"C:\Root\Reports", new[] { File(@"C:\Root\Reports", "rebuilt.txt") });
        _index.Build();

        AssertMatchesDatabaseSearch(@"C:\Root", "txt");
    }

    // 索引の有効・無効で並び順が変わらないこと（NOCASE だと英字と _ [ ] ^ の前後が索引と逆になっていた）
    [Fact]
    public void SearchUnderPath_OrdersLikeTheDatabaseForSymbolsAndMixedCase()
    {
        _repository.ReplaceEntriesByParentPath(@"C:\Sym", new[]
        {
            File(@"C:\Sym", "_under.txt"),
            File(@"C:\Sym", "b.txt"),
            File(@"C:\Sym", "A.txt"),
            File(@"C:\Sym", "[bracket].txt"),
            File(@"C:\Sym", "^caret.txt"),
            File(@"C:\Sym", "z.txt")
        });
        _index.Build();

        AssertMatchesDatabaseSearch(@"C:\Sym", "txt");
        Assert.Equal(
            new[] { "A.txt", "b.txt", "z.txt", "[bracket].txt", "^caret.txt", "_under.txt" },
            _repository.EnumerateSearchEntriesUnderPath(@"C:\Sym", Substring("txt")).Select(x => x.Name));
    }

    [Fact]
    public void SearchUnderPath_StopsWhenAborted()
    {
        SeedTree();
        _index.Build();

        Assert.Empty(_index.SearchUnderPath(@"C:\Root", Substring("txt"), () => true)!);
    }

    /// <summary>総当たりが爆発する式と、その対象になる名前（索引・DB・引き直しのどの経路でも遅くなる）。</summary>
    private static NameSearchPattern SlowRegex() => NameSearchPattern.Create("(A+)+$", useRegex: true);

    private void SeedSlowNames()
    {
        _repository.ReplaceEntriesByParentPath(@"C:\Slow", Enumerable.Range(0, 100)
            .Select(i => File(@"C:\Slow", new string('a', 60) + $"!{i:D3}!"))
            .Append(File(@"C:\Slow", "a"))
            .ToList());
    }

    // 1件の照合が長引く式でも、件数の間隔（索引）・命令数の間隔（DB）を待たずに打ち切る
    [Theory]
    [InlineData("index")]
    [InlineData("database")]
    [InlineData("changed")]
    public void SlowRegex_IsAbortedByTime(string source)
    {
        SeedSlowNames();
        _index.Build();
        if (source == "changed")
        {
            _index.MarkParentChanged(@"C:\Slow");
        }

        var pattern = SlowRegex();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        bool ShouldAbort() => stopwatch.ElapsedMilliseconds > 20;

        _ = source == "database"
            ? _repository.EnumerateSearchEntriesUnderPath(@"C:\Slow", pattern, ShouldAbort).ToList()
            : _index.SearchUnderPath(@"C:\Slow", pattern, ShouldAbort)!.ToList();

        // 時間切れの上限（10件）ではなく、打ち切りで止まっている
        Assert.False(pattern.IsExhausted);
    }

    // 上限で照合をやめたときは、そこまでに見つかった分を返す
    [Fact]
    public void SlowRegex_ReturnsWhatWasFoundWhenExhausted()
    {
        SeedSlowNames();
        _index.Build();

        var indexPattern = SlowRegex();
        Assert.Equal("a", Assert.Single(_index.SearchUnderPath(@"C:\Slow", indexPattern)!).Name);
        Assert.True(indexPattern.IsExhausted);

        var databasePattern = SlowRegex();
        _ = _repository.EnumerateSearchEntriesUnderPath(@"C:\Slow", databasePattern).ToList();
        Assert.True(databasePattern.IsExhausted);
    }
}
