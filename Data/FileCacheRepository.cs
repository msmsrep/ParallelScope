using System.Data.Common;
using System.IO;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using ParallelScope.Utilities;

namespace ParallelScope.Data;

public sealed record CachedFileSystemEntry(
    string ParentPath,
    string FullPath,
    string Name,
    bool IsFolder,
    long? SizeBytes,
    DateTime LastWriteTimeUtc,
    DateTime? CreationTimeUtc,
    int? Attributes);

/// <summary>
/// ファイルシステムのスキャン結果を SQLite にキャッシュするリポジトリ。
/// 親パス単位での排他制御と、複数親パスをまとめて更新するバッチ処理を提供する。
/// </summary>
public class FileCacheRepository
{
    private const int BulkInsertBatchSize = 1000;

    // 親パス単位の排他制御用ロック。パスごとに辞書へ実体を貯めるとフォルダ数分（数十万件）
    // 無限に増え続けるため、ハッシュで固定本数のストライプへ割り当てる
    // （別パスが同じストライプに衝突しても余分な待ちが起きるだけで、正しさには影響しない）
    private const int ParentPathLockStripeCount = 128;
    private static readonly object[] ParentPathLockStripes =
        Enumerable.Range(0, ParentPathLockStripeCount).Select(_ => new object()).ToArray();

    private static int GetLockStripeIndex(string normalizedParentPath)
    {
        return (StringComparer.OrdinalIgnoreCase.GetHashCode(normalizedParentPath) & int.MaxValue) % ParentPathLockStripeCount;
    }

    private readonly DbContextOptions<ParallelScopeDbContext> _dbOptions;
    private readonly string _connectionString;

    /// <param name="databaseDirectory">
    /// DBファイルを置くフォルダ。null（通常の起動時）ならアプリデータフォルダを使う。
    /// テストから一時フォルダを指定し、実際のキャッシュDBを壊さずに動かすための引数。
    /// </param>
    public FileCacheRepository(string? databaseDirectory = null)
    {
        var appDataDir = databaseDirectory ?? AppDataPathProvider.GetOrCreateAppDataDirectory();
        var dbPath = Path.Combine(appDataDir, "ParallelScope.sqlite");

        _connectionString = BuildConnectionString(dbPath);
        _dbOptions = BuildDbOptions(dbPath);

        try
        {
            MigrateDatabaseAndApplyPragmas(dbPath);
        }
        catch (SqliteException ex) when (IsCorruption(ex))
        {
            // 退避を when に書かないこと。フィルターは内側の using が接続を閉じるより先に評価されるため、ファイルを動かせない
            if (!TrySetAsideBrokenDatabase(dbPath))
            {
                throw;
            }

            // 中身はスキャンで作り直せるキャッシュなので、壊れていても起動は止めずに空から始める
            MigrateDatabaseAndApplyPragmas(dbPath);
        }
    }

    /// <summary>DBファイル自体が壊れていることを表すエラーか（ロックや権限など、待てば直りうるものは含めない）。</summary>
    private static bool IsCorruption(SqliteException ex)
    {
        const int SqliteCorrupt = 11;
        const int SqliteNotADatabase = 26;
        return ex.SqliteErrorCode is SqliteCorrupt or SqliteNotADatabase;
    }

    /// <summary>壊れたDBを ParallelScope.broken.sqlite へ退避する（上書きで1世代だけ残す）。動かせなければ false。</summary>
    private static bool TrySetAsideBrokenDatabase(string dbPath)
    {
        try
        {
            // プールに残った接続がファイルを掴んでいると動かせない
            foreach (var connectionString in new[] { BuildConnectionString(dbPath), BuildReadOnlyConnectionString(dbPath) })
            {
                using var connection = new SqliteConnection(connectionString);
                SqliteConnection.ClearPool(connection);
            }

            // WALを残すと、作り直したDBに古い変更が当てられかねないため先に消す
            File.Delete(dbPath + "-wal");
            File.Delete(dbPath + "-shm");
            File.Move(dbPath, Path.ChangeExtension(dbPath, ".broken.sqlite"), overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string BuildConnectionString(string dbPath) => $"Data Source={dbPath};";

    private static string BuildReadOnlyConnectionString(string dbPath) => $"Data Source={dbPath};Mode=ReadOnly;";

    /// <summary>
    /// 最新のマイグレーションID。マイグレーションを追加したら更新すること
    /// （更新し忘れは単体テストで検出する。古いままだと毎回 Migrate() が走るだけで、壊れはしない）。
    /// </summary>
    internal const string LatestMigrationId = "20260717125758_AddCreationTimeAndAttributes";

    /// <summary>
    /// 配下の絞り込み（All Files・容量集計）に使う索引。SizeBytes は絞り込みには要らないが、
    /// 無いと容量の集計で1件ずつ本体を読みに行くことになるため、末尾に持たせて索引だけで完結させる。
    /// </summary>
    internal const string PathIndexName = "IX_FileSystemEntries_IsFolder_FullPath_SizeBytes";

    /// <summary>SizeBytes を持たない以前の索引。残っていれば <see cref="UpgradePathIndex"/> が差し替える。</summary>
    internal const string LegacyPathIndexName = "IX_FileSystemEntries_IsFolder_FullPath";

    private const string CreatePathIndexSql =
        $"CREATE INDEX IF NOT EXISTS {PathIndexName} ON FileSystemEntries(IsFolder, FullPath, SizeBytes);";

    /// <summary>DbContext のオプション（SQLite接続文字列・クエリ分割設定）を構築する。</summary>
    private static DbContextOptions<ParallelScopeDbContext> BuildDbOptions(string dbPath)
    {
        // Cache=Shared は接続間でテーブルロックを共有するため、WALの「書き込み中でも読み取り可能」
        // という利点が失われ、フルスキャンの書き込み中に一覧表示の読み取りがブロックされる。
        // 既定のプライベートキャッシュ + WAL で読み書きを並行させる。
        var connectionString = BuildConnectionString(dbPath);

        return new DbContextOptionsBuilder<ParallelScopeDbContext>()
            .UseSqlite(connectionString, options =>
            {
                options.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
            })
            .AddInterceptors(PerConnectionPragmaInterceptor.Instance)
            .Options;
    }

    /// <summary>マイグレーションを適用し、DBファイルに永続化されるSQLite設定（WAL・インデックス）を整える。</summary>
    private void MigrateDatabaseAndApplyPragmas(string dbPath)
    {
        // Migrate() はEFのモデル構築と履歴照会を伴い、UIスレッドで数百msかかる（起動時はウィンドウ表示前に走る）。
        // スキーマが最新なら素の接続で済ませ、EFの初期化は最初のクエリ（バックグラウンド）まで遅らせる
        if (!IsSchemaUpToDate(dbPath))
        {
            using var db = CreateDbContext();
            db.Database.Migrate();
        }

        // journal_mode と CREATE INDEX はDBファイル側に永続化されるため起動時に1回だけ実行する。
        // 接続ごとに効くPRAGMA（synchronous等）は PerConnectionPragmaInterceptor が接続オープンの都度適用する
        using var conn = new SqliteConnection(BuildConnectionString(dbPath));
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode = WAL;";
        cmd.ExecuteNonQuery();

        // 百万件規模では索引の作成に10秒単位かかり、ウィンドウの表示がそのぶん止まる。
        // 以前の索引があれば当面はそれで足りるので、差し替えはフルスキャン後の UpgradePathIndex に任せる
        if (!LegacyPathIndexExists(conn))
        {
            cmd.CommandText = CreatePathIndexSql;
            cmd.ExecuteNonQuery();
        }
    }

    private static bool LegacyPathIndexExists(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'index' AND name = @name";
        AddParameter(cmd, "@name", LegacyPathIndexName);
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>
    /// 以前の索引が残っていれば、SizeBytes を持つ索引へ差し替える（差し替えたら true）。
    /// 作成中は他の書き込みを待たせるため、書き込みの途切れるフルスキャン完走後に呼ぶ。
    /// 途中で失敗・終了しても以前の索引が残り、次に呼ばれたときにやり直せる。
    /// </summary>
    public bool UpgradePathIndex()
    {
        // temp_store は接続に残り続けるため、プールへ戻らない専用の接続を使う
        using var conn = new SqliteConnection(_connectionString + "Pooling=False;");
        conn.Open();

        if (!LegacyPathIndexExists(conn))
        {
            return false;
        }

        using (var pragma = conn.CreateCommand())
        {
            // 普段の MEMORY のままだと、全件分の並べ替えがメモリに載る
            pragma.CommandText = "PRAGMA temp_store = FILE; PRAGMA cache_size = -16000; PRAGMA synchronous = NORMAL;";
            pragma.ExecuteNonQuery();
        }

        using var transaction = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"{CreatePathIndexSql} DROP INDEX {LegacyPathIndexName};";
        cmd.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }

    /// <summary>適用済みの最新マイグレーションが <see cref="LatestMigrationId"/> と一致するか（DBファイルが無い・読めない場合はfalse）。</summary>
    private static bool IsSchemaUpToDate(string dbPath)
    {
        if (!File.Exists(dbPath))
        {
            return false;
        }

        try
        {
            using var conn = new SqliteConnection(BuildReadOnlyConnectionString(dbPath));
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT MAX(MigrationId) FROM __EFMigrationsHistory;";
            return cmd.ExecuteScalar() as string == LatestMigrationId;
        }
        catch (SqliteException)
        {
            // 履歴テーブルが無い（作成直後の空ファイル等）。Migrate() に任せる
            return false;
        }
    }

    /// <summary>
    /// 接続オープン時に、接続単位でしか効かないPRAGMAを毎回適用するインターセプター。
    /// 以前は起動時の1接続にしか適用しておらず、接続プールに他の接続が増えると
    /// synchronous 等が既定値のまま動く不整合があった。PRAGMAの再適用はI/Oを伴わず数マイクロ秒で済む。
    /// </summary>
    private sealed class PerConnectionPragmaInterceptor : DbConnectionInterceptor
    {
        public static readonly PerConnectionPragmaInterceptor Instance = new();

        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        {
            ApplyPerConnectionPragmas(connection);
        }

        public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            ApplyPerConnectionPragmas(connection);
            return Task.CompletedTask;
        }

        private static void ApplyPerConnectionPragmas(DbConnection connection)
        {
            using var cmd = connection.CreateCommand();
            // cache_size はプールされた接続ごとに保持され続けるネイティブメモリの上限になる。
            // ホットになるのは主にインデックスページで16MBあれば十分に収まり、残りはOSのファイル
            // キャッシュが下支えするため、これ以上大きくしても体感は変わらずメモリだけ増える
            cmd.CommandText = @"
                PRAGMA synchronous = NORMAL;
                PRAGMA cache_size = -16000;
                PRAGMA temp_store = MEMORY;
                PRAGMA query_only = FALSE;
                -- チェックポイント時にWALファイルをこのサイズまで切り詰める（フルスキャンでの肥大対策）
                PRAGMA journal_size_limit = 67108864;
            ";
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// プール済みのSQLite接続を破棄し、各接続が抱えるページキャッシュ等のネイティブメモリを解放する。
    /// フルスキャン後に呼ぶ想定（スキャン中の並列アクセスで接続が増え、キャッシュを持ったまま滞留するため）。
    /// 次回アクセス時の再接続コストはローカルファイルでは数ms程度で、体感には影響しない。
    /// </summary>
    public void ReleasePooledConnections()
    {
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
        catch
        {
            // ClearAllPools はプロセス全体のプールを走査し、その時点で別スレッドが使っている接続に
            // 出くわすと SQLite Error 5 を投げることがある。メモリを返せるときに返すだけの処理なので、
            // 失敗しても次の機会に任せる（ここで投げると呼び出し側のGCや後処理まで飛んでしまう）
        }
    }

    /// <summary>指定した親パス直下のキャッシュ済みエントリ一覧を取得する。</summary>
    public List<CachedFileSystemEntry> GetEntriesByParentPath(string parentPath)
    {
        using var db = CreateDbContext();

        // ParentPath は等値条件により全行で引数と同一値になるため、行ごとにDBから文字列を
        // 生成せず引数のインスタンスを共有する（結果は一覧表示の間保持され続ける）
        return db.FileSystemEntries
            .AsNoTracking()
            .Where(x => x.ParentPath == parentPath)
            .OrderByDescending(x => x.IsFolder)
            .ThenBy(x => x.Name)
            .Select(x => new CachedFileSystemEntry(
                parentPath,
                x.FullPath,
                x.Name,
                x.IsFolder,
                x.SizeBytes,
                x.LastWriteTimeUtc,
                x.CreationTimeUtc,
                x.Attributes))
            .ToList();
    }

    /// <summary>
    /// 起動直後に裏で呼び、最初の一覧・ツリー表示で払うEFの初期化（モデル構築・クエリのコンパイル）を先に済ませる。
    /// コンパイル結果は形が同じクエリで使い回されるため、該当行の無い親パスで1回ずつ流しておけばよい。
    /// </summary>
    public void WarmUpQueries()
    {
        try
        {
            GetEntriesByParentPath(string.Empty);
            GetSubFoldersByParentPath(string.Empty);
        }
        catch
        {
            // 下準備にすぎないので、失敗しても本番のクエリが同じ初期化を払うだけ
        }
    }

    /// <summary>
    /// 指定した親パス直下のキャッシュ済みフォルダだけを取得する（フォルダツリーの子の表示用）。
    /// 直下に数万のファイルがあるフォルダでも、ファイル行を読まずに済ませる。
    /// </summary>
    public List<CachedFileSystemEntry> GetSubFoldersByParentPath(string parentPath)
    {
        using var db = CreateDbContext();

        return db.FileSystemEntries
            .AsNoTracking()
            .Where(x => x.ParentPath == parentPath && x.IsFolder)
            .Select(x => new CachedFileSystemEntry(
                parentPath,
                x.FullPath,
                x.Name,
                true,
                x.SizeBytes,
                x.LastWriteTimeUtc,
                x.CreationTimeUtc,
                x.Attributes))
            .ToList();
    }

    /// <summary>
    /// 指定した表記のままのフォルダがキャッシュに載っているか（大文字小文字も区別する）。
    /// 移動先の表記が正しいかを、ファイルシステムへ問い合わせずに確かめるために使う。
    /// </summary>
    public bool ContainsFolderPath(string fullPath)
    {
        using var db = CreateDbContext();
        db.Database.OpenConnection();
        var conn = db.Database.GetDbConnection();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM FileSystemEntries WHERE FullPath = @fullPath AND IsFolder = 1 LIMIT 1";
        AddParameter(cmd, "@fullPath", fullPath);
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>
    /// 指定フォルダ直下のエントリがキャッシュに1件でもあるか。登録ルートやその上のフォルダは
    /// 自身の行を持たないため、<see cref="ContainsFolderPath"/> だけでは「載っている」と分からない。
    /// </summary>
    public bool ContainsEntriesInParent(string parentPath)
    {
        using var db = CreateDbContext();
        db.Database.OpenConnection();
        var conn = db.Database.GetDbConnection();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM FileSystemEntries WHERE ParentPath = @parentPath LIMIT 1";
        AddParameter(cmd, "@parentPath", PathNormalizer.Normalize(parentPath));
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>指定パス配下の全ファイル（フォルダを除く）をキャッシュから再帰的に列挙する。</summary>
    /// <remarks>
    /// All Files表示は数十万件規模になるため、List へ全件マテリアライズせず reader から1件ずつ返し、
    /// 呼び出し側でViewModelへ直接変換させる（エントリ全件分の中間リストを持つとピークメモリが
    /// ほぼ倍増する）。列挙が終わるまで読み取り接続を保持するが、WALのため書き込みはブロックしない。
    /// </remarks>
    public IEnumerable<CachedFileSystemEntry> EnumerateFilesUnderPath(string rootPath)
    {
        using var db = CreateDbContext();
        db.Database.OpenConnection();
        var conn = db.Database.GetDbConnection();

        var prefixFilter = BuildPathPrefixFilter(conn, rootPath);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT ParentPath, FullPath, Name, IsFolder, SizeBytes, LastWriteTimeUtc, CreationTimeUtc, Attributes
            FROM FileSystemEntries
            WHERE IsFolder = 0
              AND " + prefixFilter.WhereClause;
        prefixFilter.AddParametersTo(cmd);

        // 同じ親フォルダのファイル数だけ同一内容の ParentPath 文字列が返るため、1インスタンスへ
        // 共有する（結果はAll Files表示のViewModelから保持され続けるので、保持メモリに直結する）
        var parentPathPool = new Dictionary<string, string>(StringComparer.Ordinal);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            yield return new CachedFileSystemEntry(
                GetPooledString(parentPathPool, reader.GetString(0)),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetBoolean(3),
                reader.IsDBNull(4) ? null : reader.GetInt64(4),
                ReadDateTime(reader, 5),
                reader.IsDBNull(6) ? null : ReadDateTime(reader, 6),
                reader.IsDBNull(7) ? null : reader.GetInt32(7));
        }
    }

    /// <summary>
    /// 「FullPath が指定フォルダ配下か」を表すWHERE句と、そこへ渡すパラメータ。
    /// 使う側は WhereClause を条件へ埋め込み、AddParametersTo でパラメータを積む。
    /// </summary>
    private sealed record PathPrefixFilter(string WhereClause, IReadOnlyList<(string Name, string Value)> Parameters)
    {
        public void AddParametersTo(DbCommand cmd)
        {
            foreach (var (name, value) in Parameters)
            {
                AddParameter(cmd, name, value);
            }
        }
    }

    /// <summary>
    /// FullPath のプレフィックス絞り込み条件を組み立てる。
    /// LIKE は既定でASCIIの大文字小文字を区別しない照合になり、FullPath のインデックス（BINARY照合）を
    /// 使えないため、配下の件数に関わらずファイル行全件（百万件規模）のスキャンになる。
    /// 代わりに「区切り文字 〜 その次の文字」のレンジ検索にするとインデックスで直接引ける
    /// （区切り文字だけがこの範囲に入るため、LIKE と同じ結果になる）。
    /// ただしレンジ検索はBINARY照合＝大文字小文字を区別するので、アドレス欄への手入力等で
    /// キャッシュ内の表記と大文字小文字が食い違うと1件も引けない。そこで、その表記で1件でも
    /// 存在するかをインデックス検索（数マイクロ秒）で先に確かめ、無い場合だけ従来のLIKEに戻す。
    /// </summary>
    private static PathPrefixFilter BuildPathPrefixFilter(DbConnection conn, string rootPath)
    {
        var normalizedRootPath = PathNormalizer.Normalize(rootPath);
        var lowerBound = PathNormalizer.WithTrailingSeparator(normalizedRootPath);
        var upperBound = lowerBound[..^1] + (char)(Path.DirectorySeparatorChar + 1);

        using var probe = conn.CreateCommand();
        probe.CommandText = "SELECT 1 FROM FileSystemEntries WHERE FullPath >= @lowerBound AND FullPath < @upperBound LIMIT 1";
        AddParameter(probe, "@lowerBound", lowerBound);
        AddParameter(probe, "@upperBound", upperBound);

        if (probe.ExecuteScalar() is not null)
        {
            return new PathPrefixFilter(
                "FullPath >= @lowerBound AND FullPath < @upperBound",
                new[] { ("@lowerBound", lowerBound), ("@upperBound", upperBound) });
        }

        return new PathPrefixFilter(
            "FullPath LIKE @prefixPattern ESCAPE '~'",
            new[] { ("@prefixPattern", EscapeLikePattern(lowerBound) + "%") });
    }

    /// <summary>同一内容の文字列を1インスタンスへ共有するためのプール引き当て。</summary>
    private static string GetPooledString(Dictionary<string, string> pool, string value)
    {
        if (pool.TryGetValue(value, out var pooled))
        {
            return pooled;
        }

        pool[value] = value;
        return value;
    }

    /// <summary>各ルートパス配下のファイル合計サイズをキャッシュから集計する（仮想「Folders」の一覧表示用）。</summary>
    public Dictionary<string, long> GetCachedTotalSizesUnderPaths(IEnumerable<string> rootPaths)
    {
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        using var db = CreateDbContext();
        db.Database.OpenConnection();
        var conn = db.Database.GetDbConnection();

        foreach (var rootPath in rootPaths)
        {
            var normalizedRootPath = PathNormalizer.Normalize(rootPath);
            if (string.IsNullOrEmpty(normalizedRootPath))
            {
                continue;
            }

            var prefixFilter = BuildPathPrefixFilter(conn, normalizedRootPath);

            using var cmd = conn.CreateCommand();
            cmd.CommandText = BuildTotalSizeSql(prefixFilter.WhereClause);
            prefixFilter.AddParametersTo(cmd);

            var total = Convert.ToInt64(cmd.ExecuteScalar());
            if (total > 0)
            {
                result[normalizedRootPath] = total;
            }
        }

        conn.Close();
        return result;
    }

    // 以下2つの集計は PathIndexName の索引だけで完結させている。索引に無い列を足すと、全件分の本体の読み取りが戻る
    internal static string BuildTotalSizeSql(string pathFilter) => @"
        SELECT COALESCE(SUM(SizeBytes), 0)
        FROM FileSystemEntries
        WHERE IsFolder = 0
          AND " + pathFilter;

    internal static string BuildFolderTotalSizesSql(string pathFilter) => @"
        SELECT substr(FullPath, length(@prefix) + 1, instr(substr(FullPath, length(@prefix) + 1), @sep) - 1) AS FirstSegment,
               SUM(COALESCE(SizeBytes, 0)) AS TotalSize
        FROM FileSystemEntries
        WHERE IsFolder = 0
          AND " + pathFilter + @"
          AND instr(substr(FullPath, length(@prefix) + 1), @sep) > 0 -- 親直下のファイルは子フォルダ合計に含めない
        GROUP BY FirstSegment COLLATE NOCASE";

    /// <summary>指定パス配下から、名前に検索語を含むエントリをキャッシュから検索して列挙する。</summary>
    /// <remarks>
    /// インクリメンタルサーチは1文字の検索語で数十万件ヒットしうるため、List へ全件マテリアライズせず
    /// 1件ずつ返して呼び出し側でViewModelへ直接変換させる（中間リストを持つとピークメモリがほぼ倍増する）。
    /// </remarks>
    /// <param name="shouldAbort">
    /// 途中で打ち切るかを返す（次の入力が来た等）。真になったら、その時点までの結果で列挙を終える。
    /// ヒットが少ない検索語ではSQLiteが配下の全行を読み終えるまで1件も返らないため、
    /// 行を受け取った側で確かめるだけでは打ち切れない。SQLiteの進捗ハンドラーから確かめて中断させる。
    /// </param>
    public IEnumerable<CachedFileSystemEntry> EnumerateSearchEntriesUnderPath(
        string rootPath, NameSearchPattern pattern, Func<bool>? shouldAbort = null)
    {
        using var db = CreateDbContext();

        // 正規表現の照合はSQLite側から呼ばせるため、接続を開く前に関数を登録する
        var conn = db.Database.GetDbConnection();
        RegisterNameMatchFunction(conn, pattern, shouldAbort);
        db.Database.OpenConnection();

        var prefixFilter = BuildPathPrefixFilter(conn, rootPath);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT ParentPath, FullPath, Name, IsFolder, SizeBytes, LastWriteTimeUtc, CreationTimeUtc, Attributes
            FROM FileSystemEntries
            WHERE " + prefixFilter.WhereClause + BuildSearchPathPreFilter(pattern) + BuildNameMatchClause(pattern) + @"
            -- 並びはファイル名索引（ASCIIの大文字へ寄せて格納）と揃える。
            -- 揃えないと、索引の有効・無効で検索結果の並びが変わってしまう。
            -- COLLATE NOCASE は小文字へ寄せて比べるため、英字と _ [ \ ] ^ ` の前後が索引と逆になる。
            -- upper() はASCIIだけを大文字へ寄せる（ICU無しのビルド）ので、索引と同じ畳み方になる
            ORDER BY IsFolder DESC, upper(Name)";
        prefixFilter.AddParametersTo(cmd);
        AddNameMatchParametersTo(cmd, pattern);

        // 同じ親フォルダ内のヒット件数分だけ同一内容の ParentPath 文字列が返るため、1インスタンスへ
        // 共有する（結果は検索結果表示のViewModelから保持され続けるので、保持メモリに直結する）
        var parentPathPool = new Dictionary<string, string>(StringComparer.Ordinal);

        using var abortHandler = AbortHandler.Install(conn, shouldAbort);

        if (TryExecuteReader(cmd) is not { } executedReader)
        {
            yield break;
        }

        using var reader = executedReader;
        while (TryRead(reader))
        {
            yield return ReadEntry(reader, parentPathPool);
        }
    }

    /// <summary>SQLiteの中断（進捗ハンドラーが打ち切りを返した）を表すエラーコード。</summary>
    private const int SqliteInterruptErrorCode = 9;

    /// <summary>
    /// 進捗ハンドラーを確かめる間隔（SQLiteの仮想マシン命令数）。
    /// 行を1件読むのに数十命令かかるので、数千行ごとに確かめる程度になる（1回の確認は数十ns）。
    /// </summary>
    private const int AbortCheckInstructionInterval = 100_000;

    /// <summary>コマンドを実行して読み取りを始める（打ち切られたら null）。最初の行を読む時点で中断されうる。</summary>
    private static DbDataReader? TryExecuteReader(DbCommand cmd)
    {
        try
        {
            return cmd.ExecuteReader();
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteInterruptErrorCode)
        {
            return null;
        }
    }

    /// <summary>次の行へ進む（打ち切られたら false）。</summary>
    private static bool TryRead(DbDataReader reader)
    {
        try
        {
            return reader.Read();
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteInterruptErrorCode)
        {
            return false;
        }
    }

    /// <summary>
    /// 接続に打ち切り用の進捗ハンドラーを付け、破棄時に外す。
    /// 外さないまま接続がプールへ戻ると、後の無関係なクエリからも古い判定が呼ばれ続けてしまう。
    /// </summary>
    private sealed class AbortHandler : IDisposable
    {
        private readonly SQLitePCL.sqlite3 _handle;

        private AbortHandler(SQLitePCL.sqlite3 handle)
        {
            _handle = handle;
        }

        public static AbortHandler? Install(DbConnection connection, Func<bool>? shouldAbort)
        {
            if (shouldAbort is null || connection is not SqliteConnection { Handle: { } handle })
            {
                return null;
            }

            SQLitePCL.raw.sqlite3_progress_handler(handle, AbortCheckInstructionInterval, _ => shouldAbort() ? 1 : 0, null);
            return new AbortHandler(handle);
        }

        public void Dispose()
        {
            SQLitePCL.raw.sqlite3_progress_handler(_handle, 0, null, null);
        }
    }

    /// <summary>ファイル名索引を組み立てるための最小限の行（行ID・親パス・名前・フォルダかどうか）。</summary>
    public readonly record struct NameIndexRow(int Id, string ParentPath, string Name, bool IsFolder);

    /// <summary>
    /// ファイル名索引の組み立て前に、必要な配列の大きさを見積もるための件数と名前の総文字数を返す。
    /// これが無いと可変長リストの倍々確保になり、150万件では確保のたびに数十MBの旧配列がLOHへ残る。
    /// 数えた後に行が増減しうるためあくまで見積もりで、足りなければ呼び出し側が広げる。
    /// </summary>
    public (int RowCount, int TotalNameLength) GetNameIndexSizeHint()
    {
        using var db = CreateDbContext();
        db.Database.OpenConnection();
        var conn = db.Database.GetDbConnection();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*), COALESCE(SUM(length(Name)), 0) FROM FileSystemEntries";

        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return (0, 0);
        }

        // SQLiteのlength()はコードポイント単位なので、サロゲートペアを含む名前があると
        // C#のstring.Length（UTF-16単位）より小さくなる。少なめに出る前提で扱う
        var rowCount = (int)Math.Min(reader.GetInt64(0), int.MaxValue);
        var totalNameLength = (int)Math.Min(reader.GetInt64(1), int.MaxValue);
        return (rowCount, totalNameLength);
    }

    /// <summary>
    /// ファイル名索引の材料を全件列挙する（<see cref="FileNameIndex"/> 用）。
    /// 索引に要るのは行ID・親パス・名前だけなので、他の列は読まない。
    /// 百万件規模になるため List 化せず1件ずつ返す。
    /// </summary>
    public IEnumerable<NameIndexRow> EnumerateNameIndexRows()
    {
        using var db = CreateDbContext();
        db.Database.OpenConnection();
        var conn = db.Database.GetDbConnection();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, ParentPath, Name, IsFolder FROM FileSystemEntries";

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            yield return new NameIndexRow(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3));
        }
    }

    /// <summary>行IDを指定してエントリ本体を取り出す（索引で絞り込んだ結果の肉付けに使う）。</summary>
    /// <remarks>
    /// 並び順は指定しない。呼び出し側が索引上の位置（＝表示順）へ並べ直せるよう、行IDを添えて返す。
    /// 親フォルダのパスは索引が同じ文字列を持っているので、DBからは読まず <paramref name="parentPathOfId"/> で受け取る
    /// （ヒットが多い検索では1件ごとの文字列の読み出しと共有化の辞書引きが効いてくるため）。
    /// 行IDは使い回されない（AUTOINCREMENT）ので、索引が持つ親フォルダとDBの行の親フォルダは必ず一致する。
    /// </remarks>
    public List<(int Id, CachedFileSystemEntry Entry)> GetEntriesByIds(IReadOnlyList<int> ids, Func<int, string> parentPathOfId)
    {
        var result = new List<(int Id, CachedFileSystemEntry Entry)>(ids.Count);
        if (ids.Count == 0)
        {
            return result;
        }

        // 索引の並び（表示順）のままだとB-treeの中を飛び回るので、行ID順にして近い葉を続けて読ませる
        var sortedIds = ids.ToArray();
        Array.Sort(sortedIds);

        using var db = CreateDbContext();
        db.Database.OpenConnection();
        var conn = db.Database.GetDbConnection();

        // SQLiteのパラメータ数には上限があるうえ、IN句が長すぎると解析コスト自体が効いてくるため小分けにする
        for (var start = 0; start < sortedIds.Length; start += IdLookupChunkSize)
        {
            var chunkLength = Math.Min(IdLookupChunkSize, sortedIds.Length - start);

            using var cmd = conn.CreateCommand();
            // 値は自前の索引が持つ行IDそのもの（外部入力ではない）だが、組み立ては数値化を通して行う
            cmd.CommandText = @"
                SELECT Id, FullPath, Name, IsFolder, SizeBytes, LastWriteTimeUtc, CreationTimeUtc, Attributes
                FROM FileSystemEntries
                WHERE Id IN (" + string.Join(",", sortedIds.Skip(start).Take(chunkLength).Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture))) + ")";

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetInt32(0);
                result.Add((id, new CachedFileSystemEntry(
                    parentPathOfId(id),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetBoolean(3),
                    reader.IsDBNull(4) ? null : reader.GetInt64(4),
                    ReadDateTime(reader, 5),
                    reader.IsDBNull(6) ? null : ReadDateTime(reader, 6),
                    reader.IsDBNull(7) ? null : reader.GetInt32(7))));
            }
        }

        return result;
    }

    /// <summary>
    /// 日時列を読む。EF CoreはSQLiteに日時を "yyyy-MM-dd HH:mm:ss[.FFFFFFF]" の文字列で書くが、
    /// <see cref="DbDataReader.GetDateTime"/> は汎用の DateTime.Parse を通すため、検索で数十万行を読むと
    /// 解析だけで目立つ時間になる。この書式に限って手で解き、それ以外は従来の解析に任せる。
    /// </summary>
    internal static DateTime ReadDateTime(DbDataReader reader, int ordinal)
    {
        return reader.GetFieldType(ordinal) == typeof(string)
            && TryParseSqliteDateTime(reader.GetString(ordinal), out var value)
                ? value
                : reader.GetDateTime(ordinal);
    }

    /// <summary>"yyyy-MM-dd HH:mm:ss[.F～FFFFFFF]" を解く（Kind は GetDateTime と同じく Unspecified）。</summary>
    internal static bool TryParseSqliteDateTime(string text, out DateTime value)
    {
        value = default;
        var s = text.AsSpan();
        if (s.Length < 19 || s.Length == 20 || s.Length > 27
            || s[4] != '-' || s[7] != '-' || s[10] != ' ' || s[13] != ':' || s[16] != ':'
            || (s.Length > 19 && s[19] != '.'))
        {
            return false;
        }

        if (!TryReadDigits(s.Slice(0, 4), out var year)
            || !TryReadDigits(s.Slice(5, 2), out var month)
            || !TryReadDigits(s.Slice(8, 2), out var day)
            || !TryReadDigits(s.Slice(11, 2), out var hour)
            || !TryReadDigits(s.Slice(14, 2), out var minute)
            || !TryReadDigits(s.Slice(17, 2), out var second))
        {
            return false;
        }

        long fractionTicks = 0;
        if (s.Length > 19)
        {
            var fraction = s.Slice(20);
            if (!TryReadDigits(fraction, out var fractionValue))
            {
                return false;
            }

            fractionTicks = fractionValue;
            for (var digits = fraction.Length; digits < 7; digits++)
            {
                fractionTicks *= 10;
            }
        }

        if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(Math.Max(year, 1), month)
            || year < 1 || hour > 23 || minute > 59 || second > 59)
        {
            return false;
        }

        value = new DateTime(year, month, day, hour, minute, second).AddTicks(fractionTicks);
        return true;
    }

    private static bool TryReadDigits(ReadOnlySpan<char> digits, out int value)
    {
        value = 0;
        foreach (var c in digits)
        {
            var digit = c - '0';
            if ((uint)digit > 9)
            {
                return false;
            }

            value = value * 10 + digit;
        }

        return true;
    }

    /// <summary>
    /// 1回のIN句にまとめる行IDの数。
    /// 小分けにしすぎると文の準備回数が効き（数千件のヒットで3倍遅い）、大きくしすぎると
    /// IN句自体の解析が重くなる（20万件で3倍遅い）。実測でこの辺りが底。
    /// </summary>
    private const int IdLookupChunkSize = 5_000;

    /// <summary>指定した親フォルダ群の直下から、名前に検索語を含むエントリを取り出す（索引が古い親フォルダの補完用）。</summary>
    /// <remarks>
    /// 親フォルダごとに接続を開き直さないよう、1本の接続・少数の文でまとめて引く。
    /// なお実測（C:\ 直下、40〜80本）では引き直しの時間はほとんど縮まらなかった ——
    /// 効いているのは接続の準備ではなく、その親フォルダの行を読んで名前を照合する部分。
    /// </remarks>
    public List<CachedFileSystemEntry> GetSearchEntriesInParents(IReadOnlyCollection<string> parentPaths, NameSearchPattern pattern, Func<bool>? shouldAbort = null)
    {
        var result = new List<CachedFileSystemEntry>();
        if (parentPaths.Count == 0)
        {
            return result;
        }

        var normalizedParentPaths = parentPaths.Select(PathNormalizer.Normalize).Distinct(StringComparer.Ordinal).ToList();

        using var db = CreateDbContext();

        var conn = db.Database.GetDbConnection();
        RegisterNameMatchFunction(conn, pattern, shouldAbort);
        db.Database.OpenConnection();

        var parentPathPool = new Dictionary<string, string>(StringComparer.Ordinal);

        // パラメータ数の上限（SQLiteの既定は32766）に余裕を持たせて小分けにする
        for (var start = 0; start < normalizedParentPaths.Count; start += ParentLookupChunkSize)
        {
            var chunkLength = Math.Min(ParentLookupChunkSize, normalizedParentPaths.Count - start);

            using var cmd = conn.CreateCommand();
            var parameterNames = new string[chunkLength];
            for (var i = 0; i < chunkLength; i++)
            {
                parameterNames[i] = "@p" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                AddParameter(cmd, parameterNames[i], normalizedParentPaths[start + i]);
            }

            cmd.CommandText = @"
                SELECT ParentPath, FullPath, Name, IsFolder, SizeBytes, LastWriteTimeUtc, CreationTimeUtc, Attributes
                FROM FileSystemEntries
                WHERE ParentPath IN (" + string.Join(",", parameterNames) + ")" + BuildNameMatchClause(pattern);
            AddNameMatchParametersTo(cmd, pattern);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add(ReadEntry(reader, parentPathPool));
            }
        }

        return result;
    }

    /// <summary>1回のIN句にまとめる親フォルダの数。</summary>
    private const int ParentLookupChunkSize = 500;

    /// <summary>ParentPath, FullPath, Name, IsFolder, SizeBytes, LastWriteTimeUtc, CreationTimeUtc, Attributes の並びで1行読む。</summary>
    private static CachedFileSystemEntry ReadEntry(DbDataReader reader, Dictionary<string, string> parentPathPool)
    {
        return new CachedFileSystemEntry(
            GetPooledString(parentPathPool, reader.GetString(0)),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetBoolean(3),
            reader.IsDBNull(4) ? null : reader.GetInt64(4),
            ReadDateTime(reader, 5),
            reader.IsDBNull(6) ? null : ReadDateTime(reader, 6),
            reader.IsDBNull(7) ? null : reader.GetInt32(7));
    }

    /// <summary>この文字数以上の検索語のときだけ、FullPath による粗い絞り込みを挟む。</summary>
    private const int SearchPathPreFilterMinQueryLength = 3;

    /// <summary>
    /// 検索語による絞り込みの前段として、FullPath 側の LIKE を足す（不要なら空文字を返す）。
    /// Name は必ず FullPath の末尾なので、`Name LIKE '%語%'` が成り立つ行は必ず
    /// `FullPath LIKE '%語%'` も成り立つ（条件としては安全な、広めの絞り込みになる）。
    /// FullPath はインデックスに載っているため、ここで外れた行はテーブル本体を読まずに捨てられる。
    /// Name の判定だけだと「1件もヒットしない検索語でも配下の全行を読む」ことになり、
    /// ドライブ直下（150万行）では読み出しだけで1.6秒かかっていた（3文字以上でおよそ半分になる）。
    /// 1〜2文字ではほとんどの行が通過して二重判定になるだけなので、その場合は足さない。
    /// </summary>
    private static string BuildSearchPathPreFilter(NameSearchPattern pattern)
    {
        // 正規表現は名前の一部を含むとは限らないので、この粗い絞り込みは使えない
        return !pattern.IsRegex && pattern.Text.Length >= SearchPathPreFilterMinQueryLength
            ? @"
              AND FullPath LIKE @namePattern ESCAPE '~'"
            : string.Empty;
    }

    /// <summary>正規表現の照合をSQLから呼べるようにする（部分一致のときはLIKEで済むため何もしない）。</summary>
    /// <remarks>
    /// 絞り込みをC#側で行うと ORDER BY が配下の全行（ドライブ直下で150万行）へかかる。
    /// SQLiteに関数として渡せば、並べ替えは一致した行だけで済む。
    /// </remarks>
    private static void RegisterNameMatchFunction(DbConnection connection, NameSearchPattern pattern, Func<bool>? shouldAbort)
    {
        if (!pattern.IsRegex || connection is not SqliteConnection sqliteConnection)
        {
            return;
        }

        // 進捗ハンドラーは命令数でしか呼ばれず、1件の照合が長引く式では数千件ぶん打ち切れない。
        // 照合の側でも時間で確かめ、打ち切りが決まったら残りは照合せずに読み飛ばす
        var lastAbortCheck = Environment.TickCount64;
        var isAborted = false;

        sqliteConnection.CreateFunction(NameMatchFunctionName, (string? name) =>
        {
            if (name is null || isAborted)
            {
                return false;
            }

            if (shouldAbort is not null && Environment.TickCount64 - lastAbortCheck >= FileNameIndex.RegexAbortCheckMilliseconds)
            {
                lastAbortCheck = Environment.TickCount64;
                isAborted = shouldAbort();
                if (isAborted)
                {
                    return false;
                }
            }

            return pattern.Matches(name);
        });
    }

    /// <summary>名前の絞り込み条件（部分一致はLIKE、正規表現は登録した関数）。</summary>
    private static string BuildNameMatchClause(NameSearchPattern pattern)
    {
        return pattern.IsRegex
            ? @"
              AND " + NameMatchFunctionName + "(Name)"
            // SQLiteのLIKEはASCIIの大文字小文字を元々区別しない（lower()もASCIIのみ折り畳む）ため、
            // 行ごとに lower(Name) の文字列を生成していた従来と同じ判定を、生成コストなしで行える
            : @"
              AND Name LIKE @namePattern ESCAPE '~'";
    }

    private static void AddNameMatchParametersTo(DbCommand command, NameSearchPattern pattern)
    {
        if (!pattern.IsRegex)
        {
            AddParameter(command, "@namePattern", "%" + EscapeLikePattern(pattern.Text) + "%");
        }
    }

    /// <summary>正規表現の照合を行う、SQLiteへ登録する関数の名前。</summary>
    private const string NameMatchFunctionName = "ps_name_matches";

    /// <summary>
    /// 単一の親パスについて、キャッシュ済みエントリを渡されたエントリ群で置き換える。
    /// キャッシュと内容が同一なら書き換えをスキップし、実際に書き換えたかどうかを返す。
    /// </summary>
    /// <remarks>
    /// フォルダを開くたびに呼ばれる一方、中身が変わっていることは稀。無変化の場合まで
    /// DELETE+INSERT（数万ファイルのフォルダでは数万行）を走らせるとフォルダ移動のたびに
    /// 書き込みとWALの肥大が発生するため、フルスキャンと同じ差分判定を通す。
    /// </remarks>
    public bool ReplaceEntriesByParentPath(string parentPath, IReadOnlyCollection<CachedFileSystemEntry> entries)
    {
        var normalizedParentPath = PathNormalizer.Normalize(parentPath);
        var lockObject = ParentPathLockStripes[GetLockStripeIndex(normalizedParentPath)];

        lock (lockObject)
        {
            var entriesByParentPath = new Dictionary<string, IReadOnlyCollection<CachedFileSystemEntry>>(StringComparer.OrdinalIgnoreCase)
            {
                [normalizedParentPath] = entries
            };

            try
            {
                using var db = CreateDbContext();
                if (SelectChangedParentPaths(db, entriesByParentPath).Count == 0)
                {
                    return false;
                }
            }
            catch
            {
                // 差分判定に失敗した場合は従来通り書き換える（書き漏らしの方が害が大きい）
            }

            ReplaceEntriesByParentPathInternal(normalizedParentPath, entries);
            return true;
        }
    }

    /// <summary>
    /// 複数の親パスについて、まとめてキャッシュを置き換える（フルスキャン時に使用）。
    /// キャッシュと内容が同一の親パスは書き換えをスキップし、実際に書き換えた親パス（正規化済み）を返す
    /// （フルスキャンの大部分は無変化なので、これで書き込み量を大幅に減らせる）。
    /// 書き換えた親パスは行IDが変わるため、呼び出し側はファイル名索引へ知らせること。
    /// </summary>
    public IReadOnlyList<string> BatchReplaceEntriesByParentPaths(IReadOnlyDictionary<string, IReadOnlyCollection<CachedFileSystemEntry>> entriesByParentPath)
    {
        if (entriesByParentPath.Count == 0)
        {
            return Array.Empty<string>();
        }

        var lockObjects = AcquireOrderedParentPathLocks(entriesByParentPath.Keys);

        try
        {
            using var db = CreateDbContext();

            var entriesByNormalizedParent = entriesByParentPath.ToDictionary(
                kv => PathNormalizer.Normalize(kv.Key),
                kv => kv.Value,
                StringComparer.OrdinalIgnoreCase);

            List<string> changedParentPaths;
            try
            {
                changedParentPaths = SelectChangedParentPaths(db, entriesByNormalizedParent);
            }
            catch
            {
                // 差分判定に失敗した場合は従来通り全て書き換える（書き漏らしの方が害が大きい）
                changedParentPaths = entriesByNormalizedParent.Keys.ToList();
            }

            if (changedParentPaths.Count == 0)
            {
                return Array.Empty<string>();
            }

            using var transaction = db.Database.BeginTransaction();
            try
            {
                DeleteEntriesForParentPaths(db, changedParentPaths);
                InsertEntriesInBulk(db, BuildEntryList(changedParentPaths, entriesByNormalizedParent));
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }

            return changedParentPaths;
        }
        finally
        {
            ReleaseLocks(lockObjects);
        }
    }

    /// <summary>バッチ内の各親パスについて、キャッシュ済みエントリと内容が異なるものだけを抽出する。</summary>
    private static List<string> SelectChangedParentPaths(
        ParallelScopeDbContext db,
        IReadOnlyDictionary<string, IReadOnlyCollection<CachedFileSystemEntry>> entriesByNormalizedParent)
    {
        var parentPaths = entriesByNormalizedParent.Keys.ToList();

        var cachedByParent = db.FileSystemEntries
            .AsNoTracking()
            .Where(x => parentPaths.Contains(x.ParentPath))
            .Select(x => new CachedFileSystemEntry(
                x.ParentPath,
                x.FullPath,
                x.Name,
                x.IsFolder,
                x.SizeBytes,
                x.LastWriteTimeUtc,
                x.CreationTimeUtc,
                x.Attributes))
            .ToList()
            .GroupBy(x => x.ParentPath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (IReadOnlyCollection<CachedFileSystemEntry>)g.ToList(), StringComparer.OrdinalIgnoreCase);

        var changedParentPaths = new List<string>();
        foreach (var (parentPath, liveEntries) in entriesByNormalizedParent)
        {
            cachedByParent.TryGetValue(parentPath, out var cachedEntries);
            if (!AreEntriesEquivalent(parentPath, cachedEntries ?? Array.Empty<CachedFileSystemEntry>(), liveEntries))
            {
                changedParentPaths.Add(parentPath);
            }
        }

        return changedParentPaths;
    }

    /// <summary>同じ親フォルダの2つの一覧が、キャッシュとして同じ内容か（並び順とサイズのNULL/0の違いは問わない）。</summary>
    internal static bool AreEntriesEquivalent(
        string normalizedParentPath,
        IReadOnlyCollection<CachedFileSystemEntry> cachedEntries,
        IReadOnlyCollection<CachedFileSystemEntry> liveEntries)
    {
        if (cachedEntries.Count != liveEntries.Count)
        {
            return false;
        }

        // FullPathはUNIQUE制約により重複しないため、集合比較で多重集合比較と等価になる
        var cachedSet = cachedEntries.Select(x => NormalizeForComparison(normalizedParentPath, x)).ToHashSet();
        return liveEntries.All(x => cachedSet.Contains(NormalizeForComparison(normalizedParentPath, x)));
    }

    /// <summary>
    /// レコードの値等価比較のための正規化。SizeBytes は書き込み経路によって NULL/0 の揺れがある
    /// （バルクINSERTは0、EF経由はNULLを書く）ため0に寄せ、ParentPath は表記揺れを正規化済みの値に寄せる。
    /// </summary>
    private static CachedFileSystemEntry NormalizeForComparison(string normalizedParentPath, CachedFileSystemEntry entry)
    {
        return entry with { ParentPath = normalizedParentPath, SizeBytes = entry.SizeBytes ?? 0L };
    }

    /// <summary>デッドロック回避のため、対象パスのストライプ番号を昇順に並べ、重複を除いてロックを取得する。</summary>
    private static List<object> AcquireOrderedParentPathLocks(IEnumerable<string> parentPaths)
    {
        var lockObjects = parentPaths
            .Select(path => GetLockStripeIndex(PathNormalizer.Normalize(path)))
            .Distinct()
            .OrderBy(index => index)
            .Select(index => ParentPathLockStripes[index])
            .ToList();

        foreach (var lockObj in lockObjects)
        {
            Monitor.Enter(lockObj);
        }

        return lockObjects;
    }

    /// <summary>取得したロックを逆順に解放する。</summary>
    private static void ReleaseLocks(List<object> lockObjects)
    {
        for (int i = lockObjects.Count - 1; i >= 0; i--)
        {
            Monitor.Exit(lockObjects[i]);
        }
    }

    private static int DeleteEntriesForParentPaths(ParallelScopeDbContext db, IReadOnlyList<string> normalizedParentPaths)
    {
        var deleteParams = string.Join(",", normalizedParentPaths.Select((_, i) => $"@p{i}"));
        var deleteSql = $"DELETE FROM FileSystemEntries WHERE ParentPath IN ({deleteParams})";

        return db.Database.ExecuteSqlRaw(
            deleteSql,
            normalizedParentPaths.Select((p, i) => new Microsoft.Data.Sqlite.SqliteParameter($"@p{i}", p)).ToArray());
    }

    /// <summary>
    /// スキャン完走後に、もう不要になった行を削除する。
    /// ・スキャン済みルート配下なのに今回訪問しなかった親パスの行（ディスクから削除された/除外されたフォルダの残骸）
    /// ・configuredRootPaths が指定された場合、どのルート配下でもない行（設定からルートを外した後の残骸）
    /// </summary>
    /// <param name="scannedRootPaths">今回実際にスキャンしたルートパス。</param>
    /// <param name="configuredRootPaths">設定済みの全ルート（オフライン等でスキャンできなかったものも含む）。nullならルート外の削除は行わない（フォルダ単位スキャン用）。</param>
    /// <param name="visitedParentPaths">
    /// スキャンで実際に訪問した正規化済みフォルダパスの集合。表記は大文字小文字まで区別して照合する
    /// （表記違いで書き込まれた親パスの行は、同じフォルダの中身の重複なので残骸として消す）。
    /// </param>
    /// <param name="unreadableParentPaths">アクセス権が無く中を確かめられなかったフォルダ。自身と配下の行は、消えたとは言えないため残す。</param>
    public int DeleteStaleEntries(
        IReadOnlyCollection<string> scannedRootPaths,
        IReadOnlyCollection<string>? configuredRootPaths,
        IReadOnlyCollection<string> visitedParentPaths,
        IReadOnlyCollection<string>? unreadableParentPaths = null)
    {
        // 呼び出し側の訪問済みセットは重複訪問の防止用に大文字小文字を区別しないため、流用せず作り直す。
        // 流用すると、アドレス欄への手入力等で表記違いのまま書き込まれた親パスが「訪問済み」とみなされ、
        // 同じフォルダの中身がキャッシュに二重に残り続ける
        var visitedSet = new HashSet<string>(visitedParentPaths, StringComparer.Ordinal);

        var normalizedScannedRoots = scannedRootPaths
            .Select(PathNormalizer.Normalize)
            .Where(p => !string.IsNullOrEmpty(p))
            .ToList();

        var normalizedConfiguredRoots = configuredRootPaths?
            .Select(PathNormalizer.Normalize)
            .Where(p => !string.IsNullOrEmpty(p))
            .ToList();

        List<string> allParentPaths;
        using (var db = CreateDbContext())
        {
            allParentPaths = db.FileSystemEntries
                .AsNoTracking()
                .Select(x => x.ParentPath)
                .Distinct()
                .ToList();
        }

        var staleParentPaths = allParentPaths
            .Where(parentPath =>
            {
                if (visitedSet.Contains(parentPath))
                {
                    return false;
                }

                if (normalizedScannedRoots.Any(root => PathNormalizer.IsAncestorOrSame(root, parentPath)))
                {
                    return unreadableParentPaths is null ||
                           !unreadableParentPaths.Any(path => PathNormalizer.IsAncestorOrSame(path, parentPath));
                }

                // スキャンできなかったルート（切断中のドライブ等）の配下は消さず、どのルート配下でもない行のみ消す
                return normalizedConfiguredRoots is not null &&
                       !normalizedConfiguredRoots.Any(root => PathNormalizer.IsAncestorOrSame(root, parentPath));
            })
            .ToList();

        if (staleParentPaths.Count == 0)
        {
            return 0;
        }

        // 対象はディスク上に存在しないフォルダなので、ライブ更新（ReplaceEntriesByParentPath）と
        // 競合する余地がなく、親パス単位のロックは取らずにバッチ削除する
        var deletedRowCount = 0;
        using (var db = CreateDbContext())
        {
            for (int i = 0; i < staleParentPaths.Count; i += BulkInsertBatchSize)
            {
                var batch = staleParentPaths.Skip(i).Take(BulkInsertBatchSize).ToList();
                deletedRowCount += DeleteEntriesForParentPaths(db, batch);
            }
        }

        return deletedRowCount;
    }

    /// <summary>
    /// WALをチェックポイントしてファイルを切り詰める。フルスキャンは全行を書き直すためWALが
    /// 数百MB規模まで肥大化することがあり、スキャン完了後に呼んで解消する（読み取り中などで
    /// 切り詰められない場合は何もしない、ベストエフォート動作）。
    /// </summary>
    public void TruncateWal()
    {
        using var db = CreateDbContext();
        db.Database.OpenConnection();
        var conn = db.Database.GetDbConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        cmd.ExecuteNonQuery();
    }

    private static List<(string ParentPath, CachedFileSystemEntry Entry)> BuildEntryList(
        IReadOnlyCollection<string> normalizedParentPaths,
        IReadOnlyDictionary<string, IReadOnlyCollection<CachedFileSystemEntry>> entriesByNormalizedParent)
    {
        var allEntries = new List<(string ParentPath, CachedFileSystemEntry Entry)>();

        foreach (var parentPath in normalizedParentPaths)
        {
            foreach (var entry in entriesByNormalizedParent[parentPath])
            {
                allEntries.Add((parentPath, entry));
            }
        }

        return allEntries;
    }

    /// <summary>1000件ずつのバッチに分けてバルクINSERTを実行する。</summary>
    private static void InsertEntriesInBulk(ParallelScopeDbContext db, List<(string ParentPath, CachedFileSystemEntry Entry)> allEntries)
    {
        for (int i = 0; i < allEntries.Count; i += BulkInsertBatchSize)
        {
            var batch = allEntries.Skip(i).Take(BulkInsertBatchSize).ToList();
            var (sql, parameters) = BuildBulkInsertCommand(batch);
            db.Database.ExecuteSqlRaw(sql, parameters);
        }
    }

    /// <summary>複数行分の INSERT 文とパラメータを組み立てる。</summary>
    private static (string Sql, object[] Parameters) BuildBulkInsertCommand(List<(string ParentPath, CachedFileSystemEntry Entry)> batch)
    {
        var sb = new StringBuilder(
            "INSERT INTO FileSystemEntries (ParentPath, FullPath, Name, IsFolder, SizeBytes, LastWriteTimeUtc, CreationTimeUtc, Attributes) VALUES ");

        // 値を裸のobjectで渡すとEFが型から変換方法を決めるため、NULL（DBNull）で
        // 「DBNull型のマッピングが無い」と落ちる。SqliteParameterに包んで渡し、NULLも通るようにする
        var parameters = new List<object>();
        for (int j = 0; j < batch.Count; j++)
        {
            var (parentPath, entry) = batch[j];
            if (j > 0)
            {
                sb.Append(",");
            }

            int pIdx = j * 8;
            sb.Append($"(@p{pIdx},@p{pIdx + 1},@p{pIdx + 2},@p{pIdx + 3},@p{pIdx + 4},@p{pIdx + 5},@p{pIdx + 6},@p{pIdx + 7})");

            parameters.Add(CreateParameter(pIdx, parentPath));
            parameters.Add(CreateParameter(pIdx + 1, entry.FullPath));
            parameters.Add(CreateParameter(pIdx + 2, entry.Name));
            parameters.Add(CreateParameter(pIdx + 3, entry.IsFolder));
            parameters.Add(CreateParameter(pIdx + 4, entry.SizeBytes ?? 0L));
            parameters.Add(CreateParameter(pIdx + 5, entry.LastWriteTimeUtc));
            // EF書き込み経路（ReplaceEntriesByParentPathInternal）とNULL表現を揃え、差分判定の誤検知を防ぐ
            parameters.Add(CreateParameter(pIdx + 6, (object?)entry.CreationTimeUtc ?? DBNull.Value));
            parameters.Add(CreateParameter(pIdx + 7, (object?)entry.Attributes ?? DBNull.Value));
        }

        return (sb.ToString(), parameters.ToArray());
    }

    private static Microsoft.Data.Sqlite.SqliteParameter CreateParameter(int index, object value)
    {
        return new Microsoft.Data.Sqlite.SqliteParameter($"@p{index}", value);
    }

    private void ReplaceEntriesByParentPathInternal(string normalizedParentPath, IReadOnlyCollection<CachedFileSystemEntry> entries)
    {
        using var db = CreateDbContext();

        // 削除と追加は1つのトランザクションにまとめる。別々だと、削除だけ確定した後に追加が
        // 失敗（書き込み待ちのタイムアウト等）したときにフォルダのキャッシュが空のまま残り、
        // 削除と追加の間に読んだ別のタブにも空の一覧が見えてしまう
        using var transaction = db.Database.BeginTransaction();

        // 追跡済みエンティティ削除の競合を避けるため、対象親パスを一括削除する
        db.Database.ExecuteSqlInterpolated($"DELETE FROM FileSystemEntries WHERE ParentPath = {normalizedParentPath}");

        if (entries.Count > 0)
        {
            var entities = entries.Select(x => new FileSystemEntryEntity
            {
                ParentPath = normalizedParentPath,
                FullPath = x.FullPath,
                Name = x.Name,
                IsFolder = x.IsFolder,
                SizeBytes = x.SizeBytes,
                LastWriteTimeUtc = x.LastWriteTimeUtc,
                CreationTimeUtc = x.CreationTimeUtc,
                Attributes = x.Attributes
            });

            db.FileSystemEntries.AddRange(entities);
        }

        db.SaveChanges();
        transaction.Commit();
    }

    /// <summary>parentPath 直下の各フォルダについて、配下ファイルの合計サイズをキャッシュから集計する。</summary>
    public Dictionary<string, long> GetCachedFolderTotalSizes(string parentPath, IEnumerable<string> folderPaths)
    {
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(parentPath))
        {
            return result;
        }

        var normalizedParentPath = PathNormalizer.Normalize(parentPath);
        var parentWithSeparator = PathNormalizer.WithTrailingSeparator(normalizedParentPath);

        var folderNameToPath = BuildFolderNameLookup(folderPaths, parentWithSeparator);
        if (folderNameToPath.Count == 0)
        {
            return result;
        }

        // 配下の全ファイル行をC#へ読み出すと、親がルート級の場合は数十万行のマテリアライズが
        // フォルダ移動のたびに発生するため、直下フォルダ名（親プレフィックス直後のセグメント）
        // 単位の合計をSQL側で集計し、転送するのは直下フォルダ数分の行だけにする。
        // プレフィックス長はUTF-16とコードポイントの数え方の差を避けるためSQL側の length() で求める
        using var db = CreateDbContext();
        db.Database.OpenConnection();
        var conn = db.Database.GetDbConnection();

        var prefixFilter = BuildPathPrefixFilter(conn, normalizedParentPath);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = BuildFolderTotalSizesSql(prefixFilter.WhereClause);

        prefixFilter.AddParametersTo(cmd);
        AddParameter(cmd, "@prefix", parentWithSeparator);
        AddParameter(cmd, "@sep", Path.DirectorySeparatorChar.ToString());

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var firstSegment = reader.GetString(0);
            if (folderNameToPath.TryGetValue(firstSegment, out var folderFullPath))
            {
                result[folderFullPath] = reader.GetInt64(1);
            }
        }

        return result;
    }

    /// <summary>LIKE のワイルドカード（% _）とエスケープ文字（~）を無効化する。パス区切りの \ と衝突しないよう ~ をエスケープ文字に使う。</summary>
    private static string EscapeLikePattern(string value)
    {
        return value.Replace("~", "~~").Replace("%", "~%").Replace("_", "~_");
    }

    private static void AddParameter(System.Data.Common.DbCommand cmd, string name, object value)
    {
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        cmd.Parameters.Add(parameter);
    }

    /// <summary>直下フォルダ名 → 正規化済みフルパス のルックアップを構築する。</summary>
    private static Dictionary<string, string> BuildFolderNameLookup(IEnumerable<string> folderPaths, string parentWithSeparator)
    {
        var folderNameToPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in folderPaths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            string normalizedPath;
            try
            {
                normalizedPath = PathNormalizer.Normalize(path);
            }
            catch
            {
                continue;
            }

            if (!normalizedPath.StartsWith(parentWithSeparator, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var relative = normalizedPath.Substring(parentWithSeparator.Length);
            if (string.IsNullOrWhiteSpace(relative))
            {
                continue;
            }

            var separatorIndex = relative.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
            var firstSegment = separatorIndex >= 0 ? relative[..separatorIndex] : relative;

            if (!string.IsNullOrWhiteSpace(firstSegment))
            {
                folderNameToPath[firstSegment] = normalizedPath;
            }
        }

        return folderNameToPath;
    }

    private ParallelScopeDbContext CreateDbContext()
    {
        return new ParallelScopeDbContext(_dbOptions);
    }
}
