---
paths:
  - "ViewModels/FolderItemViewModel.cs"
  - "ViewModels/BrowserPaneViewModel.Tree.cs"
  - "ViewModels/MainWindowViewModel.Favorites.cs"
  - "Views/BrowserPaneView.Tree.cs"
  - "Views/BrowserPaneView.xaml"
  - "Utilities/TreeNodes.cs"
  - "Utilities/VirtualFolders.cs"
---

# フォルダツリー

## 子フォルダの読み込みと仮想化

ツリーの子フォルダは必ずバックグラウンドで列挙し、コレクションごと差し替えます（`FolderItemViewModel.EnsureLoadedAsync` / `SetSubFolders`）。**ファイル一覧と同じく2段構え**で、キャッシュDBに子フォルダが載っていれば（`FileCacheRepository.GetSubFoldersByParentPath`）先にそれを出して `EnsureLoadedAsync` は返り、ファイルシステムの読み直しは裏で続けて結果を差分で寄せます（`MergeSubFolders`。既存ノードを使い回して展開状態を保つ）—— 切断中のNASでは列挙がSMBのタイムアウトまで戻らず、ツリーの展開もパスの追従も止まっていたためです。
読めなかった場合はキャッシュ由来の表示を残し、展開ボタンも消さずに次の展開で読み直させます。
同期版の `EnsureLoaded()` は持ちません —— `C:\Windows\WinSxS`（実測27,683個）のようなフォルダでは列挙だけでUIスレッドが数百ms止まり、1件ずつ `Add` すると件数分の `CollectionChanged` がUIスレッドで発生するためです（ファイル一覧の `ReplaceVisibleFileItems` と同じ考え方）。
ツリー選択の同期（`BrowserPaneView.SyncTreeSelectionToCurrentPath`）も読み込みを待つ間に別のフォルダへ移動されうるため、要求ごとに番号（`_treeSyncVersion`）を振り、割り込まれた古い同期は選択を書き戻さずに降ります。**ツリーは階層仮想化を有効にしてあります**（`FolderTreeView` の `VirtualizingPanel.IsVirtualizing="True"`）。
ここには2つ落とし穴があります。
①ONにするとFluent既定のスタイルが持つ同名のトリガーが `ItemsPanel` を素の `VirtualizingStackPanel` へ差し替え、インデント調整のマージン（`TreeItemsPanelTemplate`）を載せたセッターが無視されます（インデントが約13px→約24pxに広がる）。
スタイルのトリガーはセッターより優先されるため、**派生スタイル側にも同じトリガーを置いて入れ直します**。
②画面外のアイテムにはTreeViewItemが存在しないため、`ItemContainerGenerator.ContainerFromItem` が `null` を返し、そのままではツリー選択が深いパスに追従しません。
`BrowserPaneView.Tree.cs` の `RealizeContainer` が、無ければ `VirtualizingStackPanel.BringIndexIntoViewPublic` で表示範囲へ入れてから引き直します。
`VirtualizationMode` は `Recycling` ではなく **`Standard`** です —— Recyclingはコンテナを使い回してDataContextだけ差し替えるため、`Loaded`/`Unloaded` でパス→TreeViewItemの対応表（`_treeItemMap`）を維持している作りと噛み合いません。

## 最上位ノードのカスタマイズ

ツリー最上位のノードは表示/非表示と並び順を設定できます（設定画面の「フォルダツリー」ページ。Plus機能で、未購読の間は `TreeNodes.GetEffectiveVisibleNodes` が保存済み設定を無視して1つも表示しません）。
TreeRootsの組み立ては `MainWindowViewModel.RebuildTreeRoots()` に一本化されており、並び順・表示設定・購読状態から求めた「あるべき並び」へノードのインスタンスを使い回したまま差分で寄せます（毎回作り直すとTreeViewItemが再生成され展開状態や選択が飛ぶため）。
非表示にしたノードを開いていた場合は `LeaveHiddenVirtualFolder()` が「Folders」へ退避します。

## VirtualFolders / VirtualFolderKind

`VirtualFolders` / `VirtualFolderKind`: ツリー最上位の仮想ノード（`Folders` / `★ Favorites` / `🕘 Recent` / `🕒 Frequently Used`）の定義。
仮想パス（`::Recent::` のようにWindowsのパスに使えない `:` を含む文字列）と表示名の対訳表キーはここに集約されているので、種類を増やすときは `GetKind` / `GetPath` / `GetDisplayNameKey` を足せば呼び出し側の分岐は増えません。

## TreeNodes

`TreeNodes`: ツリー最上位ノードのカスタマイズ（表示/非表示・並び順）で使うキーの定義。
`FileListColumns` と同じ形で、キーは `VirtualFolderKind` の名前そのまま（settings.json に保存されるためリネーム不可）。
`Folders` は常に表示で並び順の対象にだけ入ります。
