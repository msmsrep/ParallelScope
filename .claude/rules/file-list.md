---
paths:
  - "ViewModels/BrowserTabViewModel*.cs"
  - "ViewModels/FileItemViewModel.cs"
  - "ViewModels/MainWindowViewModel.MemoryTrim.cs"
  - "Views/BrowserPaneView.FileList*.cs"
  - "Views/BrowserPaneView.xaml"
  - "Utilities/HiddenItemVisibility.cs"
  - "Utilities/BackgroundWorkGate.cs"
  - "Utilities/SingleFlightCoalescer.cs"
  - "Utilities/FileListCsvExporter.cs"
---

# ファイル一覧の表示

## 2段構えの表示

ファイル一覧表示は2段構え。
フォルダを開くと、まずSQLiteキャッシュ（`FileCacheRepository.GetEntriesByParentPath`、`LoadFromCacheAsync` 経由）から即座に表示し、その後バックグラウンドでファイルシステムを読み直して一覧とキャッシュを置き換え（`RefreshFromFileSystemInBackground`）、続けてキャッシュ済みの子フォルダ合計サイズを反映するパス（`ApplyCachedFolderSizesInBackground`）が走ります。
この3つの処理はすべて `Utilities/SingleFlightCoalescer<TRequest>` を介して統合されており（`_refreshCoalescer` / `_searchCoalescer` / `_folderSizeCoalescer` のそれぞれが専用インスタンスを持ち、いずれもタブ（`BrowserTabViewModel`）側にある）、実行中に連続でリクエストが来ても最新の1件だけに統合されます。
新たに `_isRunning`/`_pending*` のようなフラグの組を自前実装せず、このクラスを再利用してください。**ただしコアレサーが統合するのは1つのタブの中だけ**なので、`BrowserTabViewModel.Cache.cs` の実処理（キャッシュ読み・ライブ列挙・キャッシュ書き込み・フォルダサイズ集計）は `Task.Run` ではなくアプリ全体で1つの `Utilities/BackgroundWorkGate`（`IBrowserTabHost.BackgroundGate`）経由で走らせ、タブ数に関わらず同時実行数を一定に保ちます。
タブ数ぶんの処理を並行させるコードを足す場合は、同じくこのゲートを通してください。**ただしファイルシステムの列挙だけは別インスタンスのゲート（`IBrowserTabHost.FileSystemGate`）を通します** —— 切断中のNASへの列挙はSMBのタイムアウト（数十秒）まで枠を握るため、同じ枠だとNASのフォルダを数回開くだけで全タブのキャッシュ表示まで待たされます。**表示用ViewModel（`FileItemViewModel`）の生成は必ずバックグラウンド側（`Task.Run` の中）で済ませ、UIスレッドには出来上がった `List` だけを渡してください** —— 数万件のフォルダではこの生成自体がUIスレッドの停止時間になります。
また、ライブ更新は、表示に使ったキャッシュの内容（`_appliedCache`）と同じなら一覧の作り直しごと省きます（DBの書き換えの有無で判定しないのは、表示後に他のタブやスキャンが先に書くと書き換え無しになるため） —— フォルダ移動のたびに同じ内容の一覧を2回組み立てないためです。

## 表示モード(検索・All Files・通常)

ファイル一覧の表示モードは「検索中」「All Filesモード（フラット表示）」「通常（直下一覧）」の3状態で、優先順位は検索 > フラット > 通常です。
「All Files」トグル（`IsFlatFileViewEnabled`、`BrowserTabViewModel.FlatView.cs`）をONにすると、検索と同様にキャッシュ経由のみで（`FileCacheRepository.EnumerateFilesUnderPath`、ライブのファイルシステム走査なし）現在フォルダ配下の全ファイルを再帰的に取得し、専用の `_flatViewCoalescer` で連続リクエストを統合します。**取得は段階表示**で、全件がそろうのを待たず貯まった分から順に画面へ出します（`ApplyFlatFileView` → `PublishFlatFileView`。最初は2,000件、以降は前回の8倍の件数に達するたび）—— ドライブ直下では読み出しだけで数秒かかり、その間ずっと古い一覧のままになるためです。
表示のたびにコレクションを差し替える（＝一覧の先頭へ戻る）ので、間隔を広げて回数を数回に抑えています。
`SearchQuery` セッター・`ClearSearch()`・`IsFlatFileViewEnabled` セッター・`LoadFilesInternal` はいずれもこの優先順位を踏まえて表示を切り替えます。
バックグラウンドの直下一覧更新（`UpdateCurrentDirectoryItems`）は検索中・フラット表示中は表示中の一覧を上書きせず、`_currentDirectoryItems` だけを裏で更新し続けるので、モードをOFFに戻すと即座に最新の直下一覧が表示されます。

## 非表示タブの一覧の解放

表示していないタブは一覧を持ち続けません。
一定件数以上の一覧を持つタブは非表示になった時点で実体を手放し（`BrowserTabViewModel.OnHidden`。隠れた後に届いた結果も同じ基準で手放す）、再表示時にキャッシュから読み直します（`OnActivated`）。
小さい一覧は手放さない（切り替えのたびに空表示を挟まないため）。**基準の件数はタブ数で変わります** —— 全タブ合わせて2万件を目安に割り当て、1タブあたり1,000〜5,000件の範囲へ丸めます（`GetSuspendItemCountThreshold`）。
一律にすると開いているタブ数ぶんだけ一覧が積み上がる一方、タブが数本のうちは抱えても知れているためです。
スキャン完了後は各ペインの表示中のタブだけを再読み込みし、他のタブには印だけ付けて（`MainWindowViewModel.RefreshAfterScan` → `BrowserTabViewModel.MarkStale`）次に表示するときに読み直します（全タブを同時に再取得しないため）。

## ソート順

一覧のソート順はタブごとの状態です。
`DataGrid` 側の並びはタブを切り替えると失われるため、列キーと昇降順をタブに控え（`BrowserTabViewModel.SortColumnKey` / `IsSortAscending`）、`BrowserPaneView.ApplyActiveTabSort` が復元します。
同じタブでも一覧がコレクションごと差し替わると失われるため、`ItemsSource` の差し替えのたび（`FileListDataGrid_TargetUpdated`）にかけ直します（10万件を超える一覧は、段階表示のたびに並べ替えるとUIが固まるため、列見出しの矢印だけ先に出して並べ替えは差し替えが500ms落ち着いてから行う。タブの切り替え直後は待たずに並べる）。

## メモリ返却

大量アイテムの入れ替え後のメモリ返却はアプリ全体で1本です（`MainWindowViewModel.MemoryTrim.cs` の `RequestMemoryTrim`。5万件を超える入れ替えの2秒後に、SQLiteの接続プール破棄とLOHを含む圧縮GCを行う）。
タブごとに予約するとタブ数ぶんのブロッキングGCが立て続けに走り、回収そのものが固まりの原因になるため、タブ側（`ReplaceVisibleFileItems`）は `IBrowserTabHost.RequestMemoryTrim` で知らせるだけにします。

## BackgroundWorkGate

`BackgroundWorkGate`: タブの背景処理（キャッシュ読み・ファイルシステム列挙・キャッシュ書き込み・フォルダサイズ集計）の同時実行数をアプリ全体で絞るゲート。
既定はCPU数の半分（2〜4）。
SQLiteの接続は1本あたり最大16MBのページキャッシュを抱え、書き込みは単一ライターで直列化されるため、タブ数ぶんの並行実行はそのままメモリ増とUIの固まりになります。

## HiddenItemVisibility

`HiddenItemVisibility`: 隠し属性・システム属性のファイル/フォルダを表示するかの判定。
無料版でも使える設定で、**既定は両方とも表示**です（エクスプローラーの既定とは逆ですが、更新前から見えていたファイルが消えないことを優先しています。`AppSettings` 側もプロパティ初期化子で `true` にしてあり、この設定を持たない既存の settings.json も表示側に倒れます）。
スキャンとキャッシュは属性に関わらず全件記録し、絞り込みは表示側（`BrowserTabViewModel.ToViewModels`）だけで行うため、切り替えにスキャンし直しは不要です。
ツリーの子フォルダ列挙は `FolderItemViewModel.AttributesToSkip`（アプリ全体で1つの静的な値）に反映し、変更後は `FolderItemViewModel.Reload()` で読み込み済みの子を捨てて読み直します。

## CSV出力

`FileListCsvExporter` は同じフォルダの一時ファイルへ書き切ってから置き換えます（失敗しても上書き先を壊さない）。
`=` `+` `-` `@` で始まるName・Typeは、Excelで数式として実行されないよう先頭に `'` を付けます。
