using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using ParallelScope.Data;
using ParallelScope.Tests.TestSupport;

namespace ParallelScope.Tests.Data;

/// <summary>
/// 起動時のスキーマ確認（最新なら Migrate() を省く）が、新規・古い・最新のどのDBでも正しく動くことを確かめる。
/// </summary>
public class FileCacheRepositorySchemaTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    private string DbPath => System.IO.Path.Combine(_temp.Path, "ParallelScope.sqlite");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private ParallelScopeDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<ParallelScopeDbContext>()
            .UseSqlite($"Data Source={DbPath};")
            .Options;
        return new ParallelScopeDbContext(options);
    }

    private static CachedFileSystemEntry FileWithCreationTime(string parentPath, string name) =>
        CacheEntries.File(parentPath, name, creationTimeUtc: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

    [Fact]
    public void LatestMigrationId_MatchesLastMigrationInAssembly()
    {
        using var db = CreateDbContext();

        Assert.Equal(FileCacheRepository.LatestMigrationId, db.Database.GetMigrations().Last());
    }

    [Fact]
    public void Constructor_OnNewDatabase_CreatesLatestSchemaAndIndex()
    {
        var repository = new FileCacheRepository(_temp.Path);
        repository.ReplaceEntriesByParentPath(@"C:\Root", new[] { FileWithCreationTime(@"C:\Root", "a.txt") });

        Assert.Equal(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            repository.GetEntriesByParentPath(@"C:\Root").Single().CreationTimeUtc);
        Assert.True(IndexExists(FileCacheRepository.PathIndexName));
    }

    [Fact]
    public void Constructor_OnOutdatedDatabase_AppliesPendingMigrations()
    {
        // 作成日時・属性の列が無い時点のスキーマで止めたDB
        using (var db = CreateDbContext())
        {
            db.GetService<IMigrator>().Migrate("20260711104727_RemoveUnusedIndexes");
        }

        SqliteConnection.ClearAllPools();

        var repository = new FileCacheRepository(_temp.Path);
        repository.ReplaceEntriesByParentPath(@"C:\Root", new[] { FileWithCreationTime(@"C:\Root", "a.txt") });

        Assert.Equal(32, repository.GetEntriesByParentPath(@"C:\Root").Single().Attributes);
        using var check = CreateDbContext();
        Assert.Empty(check.Database.GetPendingMigrations());
    }

    [Fact]
    public void Constructor_OnUpToDateDatabase_KeepsExistingEntries()
    {
        var first = new FileCacheRepository(_temp.Path);
        first.ReplaceEntriesByParentPath(@"C:\Root", new[] { FileWithCreationTime(@"C:\Root", "a.txt") });
        first.ReleasePooledConnections();

        var second = new FileCacheRepository(_temp.Path);

        Assert.Equal("a.txt", second.GetEntriesByParentPath(@"C:\Root").Single().Name);
        Assert.True(IndexExists(FileCacheRepository.PathIndexName));
    }

    // 大きなDBでは索引の作成に時間がかかるため、起動時には手を付けない
    [Fact]
    public void Constructor_OnDatabaseWithLegacyIndex_LeavesItForLater()
    {
        CreateDatabaseWithLegacyIndex();

        _ = new FileCacheRepository(_temp.Path);

        Assert.True(IndexExists(FileCacheRepository.LegacyPathIndexName));
        Assert.False(IndexExists(FileCacheRepository.PathIndexName));
    }

    [Fact]
    public void UpgradePathIndex_ReplacesLegacyIndexAndKeepsTotals()
    {
        CreateDatabaseWithLegacyIndex();
        var repository = new FileCacheRepository(_temp.Path);
        var folders = new[] { @"C:\Root\Sub" };
        Assert.Equal(300, repository.GetCachedTotalSizesUnderPaths(new[] { @"C:\Root" })[@"C:\Root"]);

        Assert.True(repository.UpgradePathIndex());

        Assert.False(IndexExists(FileCacheRepository.LegacyPathIndexName));
        Assert.True(IndexExists(FileCacheRepository.PathIndexName));
        Assert.Equal(300, repository.GetCachedTotalSizesUnderPaths(new[] { @"C:\Root" })[@"C:\Root"]);
        Assert.Equal(200, repository.GetCachedFolderTotalSizes(@"C:\Root", folders)[@"C:\Root\Sub"]);
        Assert.False(repository.UpgradePathIndex());
    }

    [Fact]
    public void SizeQueries_ReadOnlyTheIndex()
    {
        _ = new FileCacheRepository(_temp.Path);
        const string pathFilter = "FullPath >= @lowerBound AND FullPath < @upperBound";

        AssertCovered(FileCacheRepository.BuildTotalSizeSql(pathFilter));
        AssertCovered(FileCacheRepository.BuildFolderTotalSizesSql(pathFilter));
    }

    private void AssertCovered(string sql)
    {
        using var conn = new SqliteConnection($"Data Source={DbPath};");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
        foreach (var name in new[] { "@lowerBound", "@upperBound", "@prefix", "@sep" }.Where(sql.Contains))
        {
            cmd.Parameters.AddWithValue(name, "x");
        }

        using var reader = cmd.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Contains($"USING COVERING INDEX {FileCacheRepository.PathIndexName}", reader.GetString(3));
    }

    /// <summary>SizeBytes を持たない索引だった頃のDBを作る（直下に100バイト、Sub に200バイト）。</summary>
    private void CreateDatabaseWithLegacyIndex()
    {
        var repository = new FileCacheRepository(_temp.Path);
        repository.ReplaceEntriesByParentPath(@"C:\Root", new[] { CacheEntries.File(@"C:\Root", "a.txt", 100), CacheEntries.Folder(@"C:\Root", "Sub") });
        repository.ReplaceEntriesByParentPath(@"C:\Root\Sub", new[] { CacheEntries.File(@"C:\Root\Sub", "b.txt", 200) });

        using (var conn = new SqliteConnection($"Data Source={DbPath};"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"DROP INDEX {FileCacheRepository.PathIndexName};" +
                $"CREATE INDEX {FileCacheRepository.LegacyPathIndexName} ON FileSystemEntries(IsFolder, FullPath);";
            cmd.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
    }

    private bool IndexExists(string indexName)
    {
        using var conn = new SqliteConnection($"Data Source={DbPath};");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = $name;";
        cmd.Parameters.AddWithValue("$name", indexName);
        return (long)cmd.ExecuteScalar()! == 1;
    }

    // キャッシュは作り直せるので、壊れていても起動できなければならない
    [Fact]
    public void Constructor_OnAFileThatIsNotADatabase_StartsOverAndKeepsACopy()
    {
        File.WriteAllText(DbPath, new string('x', 8192));

        AssertUsable(new FileCacheRepository(_temp.Path));

        Assert.StartsWith("xxxx", File.ReadAllText(_temp.Combine("ParallelScope.broken.sqlite")));
    }

    [Fact]
    public void Constructor_OnADatabaseWithBrokenPages_StartsOver()
    {
        AssertUsable(new FileCacheRepository(_temp.Path));
        SqliteConnection.ClearAllPools();

        // 先頭のヘッダーだけ残して、以降のページを壊す
        var bytes = File.ReadAllBytes(DbPath);
        Array.Fill(bytes, (byte)0xFF, 100, bytes.Length - 100);
        File.WriteAllBytes(DbPath, bytes);

        AssertUsable(new FileCacheRepository(_temp.Path));
    }

    private static void AssertUsable(FileCacheRepository repository)
    {
        repository.ReplaceEntriesByParentPath(@"C:\Root", new[] { FileWithCreationTime(@"C:\Root", "a.txt") });
        Assert.Equal("a.txt", repository.GetEntriesByParentPath(@"C:\Root").Single().Name);
    }
}
