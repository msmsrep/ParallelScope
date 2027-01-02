---
paths:
  - "Data/**/*.cs"
  - "Migrations/**/*.cs"
  - "ViewModels/MainWindowViewModel.Settings.cs"
  - "ViewModels/MainWindowViewModel.Favorites.cs"
---

# データ層と設定の永続化

## キャッシュDBとsettings.json

データ層（`Data/`）: `ParallelScopeDbContext`（EF Core + SQLite、WALジャーナルモード、PRAGMA設定は `FileCacheRepository` のコンストラクタで調整）がファイル一覧キャッシュ（`FileSystemEntryEntity`、テーブル `FileSystemEntries`）を支えます。
DBファイルが壊れていた場合（SQLiteのエラー11・26）は `ParallelScope.broken.sqlite` へ退避して空から作り直します（スキャンで作り直せるキャッシュのために起動を止めない）。
`AppSettingsRepository` は `AppSettings`（ルートパス・除外パス・フルスキャン間隔時間・All Filesモードの有効状態・配色テーマなど）を `settings.json` として永続化します。**アクセス実績（`FolderUsages`。「最近」「よく使う」の元データ）は200件で頭打ち**にします（`MainWindowViewModel.MaxFolderUsages` / `TrimFolderUsages`。上限が無いと訪問したフォルダの数だけファイルが際限なく育ち、移動のたびの書き出しが重くなっていく）。
捨てるのは最終アクセスが古いものからですが、「よく使う」に並ぶ回数上位10件は最近触っていなくても残します —— 捨てると回数が0から数え直しになり、よく使うフォルダが一覧から消えてしまうためです。
絞り込みは新しいフォルダを開いたときと設定の読み込み時に行い、ファイルへ反映されるのは次に保存が走ったときです。**`Save` は書き出しを予約するだけで、実際にファイルへ書くのは300ms後**です（フォルダ移動1回でタブ構成とアクセス実績の2回、タブの開閉ではさらに増えるため、そのたびにUIスレッドから同期I/Oを行わないため）。
保留分は `Load` の冒頭で必ず書き出されるので「書いた直後に読める」ことは保たれ（保留内容は settings.json のパス単位でプロセス全体に持つため、別インスタンスから読んでも同じ）、終了時は `MainWindow_Closed` → `MainWindowViewModel.FlushPendingSettings()` で書き切ります。
**設定ファイルがあるのに読めなかった場合（ロック中・権限なし等）は、少し待って読み直し、それでも駄目なら `LoadFailed` を立てて以後の `Save` を何もしません** —— 手元の既定値で上書きすると、読めなかっただけの設定が消えるためです。
この間は自動フルスキャンも止め（ルートが空に見え、全ルートのキャッシュが残骸として消えるため）、起動後に利用者へ知らせます。
フルスキャン間隔は `AppSettings.NormalizeFullScanIntervalHours` で `MaxFullScanIntervalHours` 以下に収めます（`DispatcherTimer` の上限を超えると例外で起動できなくなる）。
どちらも保存先フォルダは `AppDataPathProvider` 経由で解決します。
永続化したい状態を増やす場合は `AppSettings` にプロパティを足した上で、`MainWindowViewModel.Settings.cs` の `SaveSettings()` ヘルパー（現在の全設定値から `AppSettings` を組み立てて保存する一箇所）に反映し、変更のたびに呼び出すようにしてください（タブ側で変わる設定は `IBrowserTabHost` 経由でシェルに知らせて保存します。`IsFlatFileViewEnabled` セッター → `OnFlatFileViewEnabledChanged()` がその実装例です）。**「あるフォルダ配下か」の絞り込みに `FullPath LIKE 'プレフィックス%'` を使わないでください** —— SQLiteのLIKEは既定でASCIIの大文字小文字を区別しない照合になるためBINARY照合のインデックスを使えず、配下の件数に関わらずファイル行全件（百万件規模で数百ms）のスキャンになります。
代わりに `FileCacheRepository.BuildPathPrefixFilter` が返す条件を使ってください（区切り文字とその次の文字でレンジ検索し、その表記でキャッシュに1件も無いときだけ従来のLIKEへ戻します。手入力等でキャッシュ内の表記と大文字小文字が食い違う場合の保険）。

## 配下の絞り込みに使う索引

`(IsFolder, FullPath, SizeBytes)` の索引（`FileCacheRepository.PathIndexName`）はマイグレーションではなく生SQLで作ります。
末尾の `SizeBytes` は容量の集計（`BuildTotalSizeSql` / `BuildFolderTotalSizesSql`）を索引だけで完結させるためのものです。集計のクエリに索引に無い列を足すと、全件分の本体の読み取りが戻ります（単体テストで検出します）。
**列を変えるときは索引の名前も変えてください** —— `CREATE INDEX IF NOT EXISTS` は同じ名前があると何もしません。
百万件規模では作成に10秒単位かかるため、以前の索引（`LegacyPathIndexName`）があるDBでは起動時に作らず、フルスキャン完走後の `UpgradePathIndex` で差し替えます（作成中は他の書き込みが待たされるため、スキャンの書き込みが終わってから行う）。

## マイグレーション

コマンドはルートの CLAUDE.md を参照。
マイグレーションを追加したら `FileCacheRepository.LatestMigrationId` も更新してください（起動時はこれと適用済みIDが一致すれば `Migrate()` を省き、EFの初期化をUIスレッドから外しています。更新し忘れは単体テストで検出します）。
