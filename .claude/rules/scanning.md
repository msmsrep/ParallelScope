---
paths:
  - "ViewModels/MainWindowViewModel.Scanning.cs"
  - "MainWindow.Scanning.cs"
  - "Data/FileCacheRepository.cs"
---

# スキャン

## 走査と書き込み

フルスキャン・フォルダ単位スキャンはファイルシステムをウェーブ（複数ディレクトリの束）単位で並列列挙しながら走査し（`MainWindowViewModel.Scanning.cs`。NAS等の高レイテンシなパスで列挙の往復時間が直列に積み上がるのを防ぐため）、100フォルダごとにSQLiteへバッチ書き込みします（`FileCacheRepository.BatchReplaceEntriesByParentPaths`）。
書き込みは差分方式で、バッチ内の各親パスをキャッシュ済み内容と比較し、変化があった親パスだけをDELETE+INSERTします（戻り値は実際に書き換えた親パス数）。
スキャンが完走した場合は、訪問しなかった親パスの残骸行の削除（`FileCacheRepository.DeleteStaleEntries`）、以前の索引が残っていれば差し替え（`UpgradePathIndex`。`data.md` 参照）、WALファイルの切り詰め（`TruncateWal`）が続けて実行されます。
列挙は `IgnoreInaccessible = false` で行います —— 直下だけの列挙で `true` にすると、アクセスを拒否されたフォルダが例外にならず「空」に見え、キャッシュを空で上書きしてしまうためです。
拒否されたフォルダはキャッシュを書き換えず、自身と配下を残骸の掃除からも外します。
ルート自体は完走扱いのままです（`C:\` のように常に読めないフォルダを含むルートで、掃除が二度と走らなくなるため）。
キャンセルは協調的に行われます。
スキャンループでは `Task.Run` のデリゲート内で `ThrowIfCancellationRequested()` を呼ばず、`token.IsCancellationRequested` をチェックして早期returnします。
実際の `OperationCanceledException` は `Task.Run` 完了後に `ScanFolderSubtreesAsync` 側で投げられ、`MainWindow.Scanning.cs` の `RunFullScanCoreAsync` で捕捉されます（`Task.Run` のデリゲート内で例外を投げると、実際には正しく捕捉されているにもかかわらずVisual Studioのデバッガが「ユーザーコードで未処理の例外」として誤検知して停止することがあるため、例外の送出位置をバックグラウンドデリゲートの外に置いています）。

## フルスキャンの実行制御

フルスキャンの実行制御も `SingleFlightCoalescer` に載せています（`MainWindow.Scanning.cs` の `_fullScanCoalescer`）。
設定画面から「Save and Full Scan」を押すと `RequestFullScanFromSettings()` が実行中のスキャンをキャンセルしたうえで要求を投入し、キャンセルされた実行が終わり次第コアレサーが新しい方を流します。
起動時・定期タイマーからの自動フルスキャン（`RequestAutomaticFullScan()`）は完了メッセージを出さず、`IsBusy` が真の間は要求を投入しません（重ねて走らせない）。
コアレサーは待機の再開をUIスレッドに固定しないため、本体は `Dispatcher.InvokeAsync` 経由で実行しています。
