---
paths:
  - "Utilities/DirectoryAvailabilityChecker.cs"
  - "Utilities/VolumeAvailabilityTracker.cs"
  - "Utilities/Path*.cs"
  - "ViewModels/BrowserTabViewModel.Navigation.cs"
  - "ViewModels/BrowserTabViewModel.Cache.cs"
  - "ViewModels/MainWindowViewModel.TabHost.cs"
  - "ViewModels/FolderItemViewModel.cs"
---

# 存在確認・切断中のボリューム・パスの表記

## DirectoryAvailabilityChecker / VolumeAvailabilityTracker

`DirectoryAvailabilityChecker` / `VolumeAvailabilityTracker`: UIスレッドからの存在確認（2秒で打ち切り、時間切れは存在する扱い）と、つながらないボリューム（切断中のNASの共有・ネットワークドライブ。キーは `Path.GetPathRoot`）の台帳。
一度つながらないと分かったボリュームは、復帰を確かめる専用スレッド（15秒おき。`VolumeRestored` で通知し、`MainWindowViewModel.RefreshAfterVolumeRestored` が表示中のタブを読み直す）以外からは問い合わせず、移動はキャッシュの内容で即座に開き、ライブ列挙は省きます。
ボリュームごと見えない場合も、キャッシュに載っているフォルダ（`IBrowserTabHost.CanOpenOffline`。登録ルートとその祖先も含む）なら開けます。
載っていないパスは打ち間違いと区別できないため開きませんが、以前に開いていた場所へ戻る移動（タブの復元・開き直し・複製・戻る/進む。`isKnownPath`）だけは開きます —— 別の場所へ寄せると、その状態が保存されて再接続しても戻らないためです。
ファイルシステムへ問い合わせるコードを足すときは、先に `IsUnreachable` を確かめ、失敗したら `ReportFailure` で知らせてください。
ブロックしうる確認はスレッドプールではなく `LongRunning` の専用スレッドで行います（時間切れで見捨てた確認がSMBのタイムアウトまでプールのスレッドを握り、アプリ全体の `Task.Run` が遅れるため）。

## PathNormalizer

`PathNormalizer`: パスの正規化・比較・祖先判定（以前はViewModel・コードビハインド・リポジトリの間で重複実装されていました）。

## PathCasingResolver

`PathCasingResolver`: 移動先パスの大文字小文字を実際の表記へそろえる（登録済みルートの配下はルートの表記を優先。キャッシュにその表記のフォルダが載っていればファイルシステムへは問い合わせない）。
`PathNormalizer` は大文字小文字をそろえないため、アドレス欄に小文字で打つと同じフォルダの中身が別の親パスとしてキャッシュに二重に書き込まれていました。
`LoadFilesInternal` が `DirectoryAvailabilityChecker.ResolveExistingOrTimedOut` 経由で、存在確認と一緒にバックグラウンドで呼びます。
あわせて `FileCacheRepository.DeleteStaleEntries` は訪問済みの判定を大文字小文字まで区別して行い、表記違いで残った親パスの行を残骸として消します。
