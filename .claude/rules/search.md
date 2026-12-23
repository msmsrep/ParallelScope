---
paths:
  - "ViewModels/BrowserTabViewModel.Search.cs"
  - "ViewModels/BrowserTabViewModel.cs"
  - "ViewModels/MainWindowViewModel.Search.cs"
  - "ViewModels/MainWindowViewModel.NameIndex.cs"
  - "ViewModels/MainWindowViewModel.Scanning.cs"
  - "Data/FileNameIndex.cs"
  - "Data/FileCacheRepository.cs"
  - "Utilities/NameSearch*.cs"
  - "Utilities/SearchPerfTrace.cs"
---

# 検索・正規表現・ファイル名索引

## インクリメンタルサーチ

検索はインクリメンタルサーチで、ボタン/Enterキー起動ではありません。
検索用の `TextBox` は `UpdateSourceTrigger=PropertyChanged` で `SearchQuery` にバインドされており、そのプロパティセッター（`BrowserTabViewModel.cs`）が入力の都度 `RequestSearch` を呼び、`_searchCoalescer` を経由します。
検索完了前に表示中の一覧をクリアしない（入力の都度ちらつかせないため）設計になっており、結果は `ReplaceVisibleFileItems` の追加/削除/更新の差分適用で反映されます。
専用の「Clear」ボタンは無く、検索欄を空にすると `SearchQuery` セッターが非公開の `ClearSearch()` を呼んで元の表示に戻します。**取得はAll Filesと同じ段階表示**で、全件そろうのを待たず貯まった分から順に出します（最初は2,000件、以降は前回の8倍。結果は並べ替え済みで返るため途中経過は最終結果の先頭部分になります）。
ただし**次の入力で絞り込むために控えるのは全件そろった結果だけ**です（`PublishSearchResults` の `isComplete`）—— 途中経過を控えると、そこから絞り込んだときに取りこぼします。**検索語を打ち足した場合はキャッシュDBを引き直さず、直前に完了した検索の結果から絞り込みます**（`TryNarrowCompletedSearch`。`%repo%` に一致する名前は必ず `%rep%` にも一致するので、新しい結果は必ず前回の結果の部分集合になる）—— ドライブ直下では1回あたり数百msかかるためです。
控えた結果はキャッシュが変わりうる操作（`RefreshCurrentFolder` / `MarkStale` / 一覧を手放したとき（`OnHidden`） / `ClearSearch`）で捨てます。
名前の判定に `OrdinalIgnoreCase` を使わず `Utilities/NameSearchMatcher` を通すのは、SQLiteのLIKEと同じ「ASCIIの大文字小文字だけ無視する」畳み方に揃えるためです（揃えないと、打ちながら絞り込んだ場合とDBを引き直した場合とで件数が変わります）。

## 正規表現での検索

正規表現での検索もPlus機能です（設定画面の「検索」ページ。既定は無効で、切り替えは即時反映・即保存）。
検索語と照合方法は `Utilities/NameSearchPattern` にまとめてあり、キャッシュDB・ファイル名索引・打ちながらの絞り込みが同じインスタンスを共有します（判定がずれると、索引の有無や打ち方で件数が変わってしまうため）。**判定対象はASCIIの大文字へ寄せたファイル名**で、正規表現も `IgnoreCase` 付きで評価します —— 索引は畳んだ名前しか持っていないので、DB側も同じ形へ寄せないと索引の有効・無効で結果が食い違います。
キャッシュDB側の絞り込みは `Name LIKE` の代わりに SQLite へ登録した関数（`FileCacheRepository.RegisterNameMatchFunction`）で行います —— C#側で絞ると `ORDER BY` が配下の全行（ドライブ直下で150万行）にかかるためです。**打ちかけで式が成立しない間は検索そのものを見送り**、一覧は据え置いて `BrowserTabViewModel.IsSearchQueryInvalid` で検索欄を赤くするだけにします（1文字打つたびに一覧が消えないため）。
正規表現のときは打ち足しても結果が前回の部分集合になるとは限らないので、`TryNarrowCompletedSearch` の使い回しは行わず必ず引き直します。**重い式で検索が詰まらないよう**、照合は1件100msで打ち切り、時間切れが10件に達したら以降は照合せず（`NameSearchPattern.IsExhausted`）、見つかった分だけ出して検索欄を赤くします。
1件が長引くと件数・命令数の間隔では打ち切りを確かめられないため、索引・DBとも正規表現のときは50msごとにも確かめます。
設定と購読状態の判定は `MainWindowViewModel.Search.cs` に集約し、切り替え時は `NotifySearchModeChanged()` が全タブへ検索し直させます。

## ファイル名索引

ファイル名索引（検索の高速化）もPlus機能です（設定画面の「検索」ページ。既定は無効）。
`Data/FileNameIndex.cs` が全ファイル/フォルダの名前をメモリへ載せ、`BrowserTabViewModel.SearchCacheEntries` が `IBrowserTabHost.NameIndex` 経由でそちらを使います（無効・未完成なら `null` が返り、従来どおりキャッシュDBへ問い合わせます）。
実測（150万件）で1回の検索が約400ms→約20ms、メモリは約160MB増、構築は約1秒。
名前は1件ずつ `string` を持たず1本の配列へ詰め、親フォルダのパスは重複排除して別配列に持ちます（1件ずつ持つと数倍になるため）。**組み立て用の配列は `FileCacheRepository.GetNameIndexSizeHint()` で事前に数えた件数・総文字数ちょうどで一度に確保します** —— 可変長リストの倍々確保と、並べ替え時の `ToArray()` によるコピーで、150万件では80MB規模の char 配列が同時に3〜4本LOHへ残り、組み立て中のピークが steady state の3倍近くになっていました（見積もりはSQLiteの `length()` がコードポイント単位のためサロゲートペアで足りなくなることがあり、その場合だけ広げます）。
組み立て直後は並べ替え前の配列が用済みになるので、`MainWindowViewModel.NameIndex.cs` から `RequestMemoryTrim` でOSへの返却を予約します。**格納順は画面の表示順（フォルダが先、次に名前の昇順）**で、検索結果を上から順に流して返せるようにしてあります —— SQLの `ORDER BY` は全件そろうまで1件も返さないため（150万行で最初の1件まで約1.5秒）、並べ替えを索引側に持たないと検索の段階表示が効きません。
この並びに合わせて `EnumerateSearchEntriesUnderPath` の `ORDER BY` も `upper(Name)`（ASCIIだけ大文字へ寄せる）に、複数ルートを横断する検索の並べ替えも `NameSearchMatcher.FoldedComparer` にしてあります（索引の有効・無効で一覧の順番を変えないため。`COLLATE NOCASE` は小文字へ寄せて比べるので、英字と `_` `[` `^` 等の前後が索引と逆になります）。
検索は用済みになったら列挙の途中で打ち切ります —— ヒットの少ない検索語では次のヒットまで配下の全行を読み切ってしまうため、キャッシュDB側はSQLiteの進捗ハンドラー（`FileCacheRepository.AbortHandler`。接続をプールへ返す前に必ず外す）、索引側は走査ループの中で `shouldAbort` を確かめます。**索引はキャッシュDBのある時点の写しなので、その後に書き換わった親フォルダは `MarkParentChanged` で控え、検索時にその分だけDBから引き直して混ぜます** —— そうしないと、フォルダを開いて最新化した内容が次のスキャンまで検索に出てきません。
スキャン（フル・フォルダ単位）で書き換えた親フォルダも同じく控えます（`MainWindowViewModel.Scanning.cs` の `WriteScanBatch`。書き換えで行IDが変わるため、控えないとそのエントリが検索結果から消えます）。
控えは索引ごとに持ち、組み立て中の変更は作りかけの索引にも積みます（`FileNameIndex.Build`。組み立て中に `Clear()` されたら出来上がりは差し替えずに捨てます）。
組み立て中に来た作り直しの要求は捨てず、終わったあとにもう一度組み立てます（`RunNameIndexBuildLoop`）。
スキャンが完走しなかった場合は、捨てていた索引だけ `OnScanInterrupted` で作り直します。
控えた本数が200を超えたら索引を捨てます（引き直しが増えるほど速さが帳消しになるため。次のフルスキャン完了時に `RefreshAfterScan` → `ApplyNameIndexState` で作り直されます）。
組み立て・破棄の判定は設定と購読状態の両方を見る `MainWindowViewModel.NameIndex.cs` に集約しています。

## SearchPerfTrace

`SearchPerfTrace`: 検索1回ぶんの所要時間の内訳（出どころ・DB/索引からの取り出し・ViewModel生成・画面反映）を測る計測用の仕組み。
環境変数 `PARALLELSCOPE_SEARCH_PERF=1` のときだけ、アプリデータフォルダの `search-perf.log` へ1検索1行で追記します（MSIX実行でもユーザー環境変数は引き継がれる）。
常時有効にしないのは、テストから実際のアプリデータフォルダへ書かせないためです。
