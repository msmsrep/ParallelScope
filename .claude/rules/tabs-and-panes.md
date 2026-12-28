---
paths:
  - "ViewModels/MainWindowViewModel*.cs"
  - "ViewModels/BrowserPaneViewModel*.cs"
  - "ViewModels/BrowserTabViewModel*.cs"
  - "ViewModels/IBrowserTabHost.cs"
  - "ViewModels/ClosedTabState.cs"
  - "Views/BrowserPaneView.Tabs.cs"
  - "Views/IBrowserPaneHost.cs"
  - "MainWindow.xaml.cs"
  - "MainWindow.SplitView.cs"
  - "Data/PaneStateSettings.cs"
---

# ペイン・タブ・2画面・構成の復元

## ViewModelの3層構成

ViewModelは「シェル」「ペイン」「タブ」の3層構成です。
`MainWindowViewModel`（シェル）はアプリ全体で1つしかない状態 —— 設定・キャッシュDB・フォルダツリー・お気に入り／アクセス実績・スキャン —— を持ち、`BrowserPaneViewModel`（ペイン）はタブの束（`Tabs` / `ActiveTab`）と開閉・切り替え・並べ替え、そのペインのフォルダツリー（`RootFolders` / `TreeRoots` / 仮想ノード。`BrowserPaneViewModel.Tree.cs`）を、`BrowserTabViewModel`（タブ）は1つの閲覧状態 —— 現在パス・戻る/進む履歴・検索語・All Filesモード・一覧のソート順と、それに対応するファイル一覧 —— を持ちます。
タブはアプリ全体の状態を複製せず、`IBrowserTabHost`（実装は `MainWindowViewModel.TabHost.cs` の明示的インターフェース実装）経由でシェルから借ります。
画面（XAMLのバインディング・コードビハインド）は引き続き `MainWindowViewModel` だけを見ればよいよう、`CurrentPath` / `FileItems` / `SearchQuery` / `IsFlatFileViewEnabled` / `CanGo*` と各ナビゲーションAPIはアクティブタブ（`ActiveTab`）への委譲になっており、タブ側の `PropertyChanged` は同名で再送出されます。

## 2画面(分割表示)

2画面（分割表示）もPlus機能です。
メニューの「画面を分割する」で `MainWindowViewModel.EnableSplitView()` / `DisableSplitView()` を呼び、`MainWindow.SplitView.cs` の `RebuildPaneLayout()` がペインとスプリッターを組み立て直します（ペインをXAMLに直接置かないのはこのため）。
分割をやめるときは閉じる側のタブを残る側の末尾へ移し、上限20を超える分だけ古いもの（左側。表示中のタブは除く）から閉じて、閉じたタブの履歴へ積みます（移す間にタブを表示しないので、遅延中のタブは遅延のまま移ります）。
右クリックの「このペインを閉じる」（2画面のときだけメニューに出す）は `IBrowserPaneHost.ClosePane(pane, moveTabs: true)` → `MainWindowViewModel.ClosePane` で、閉じるペインを名指しして畳みます（`DisableSplitView()` は「操作対象を残して反対側を閉じる」呼び方をするだけの薄いラッパー）。
1画面のときに右クリックの「反対側のペインで開く」を選んだ場合は、そこで分割してから開きます（`IBrowserPaneHost.OpenSplitViewPane`。ペインのビューは組み立て時のパスでツリー選択を合わせるため、`ApplySplitViewState()` を呼ぶ前に新しいペインを目的のフォルダへ移しておきます）。
操作対象のペイン（`ActivePane`）はクリック・フォーカス移動と `F6` で切り替わり、分割中だけ枠線（`BrowserPaneViewModel.ShowsActiveHighlight`）で示します。
切り替えるときはキーボードフォーカスも一覧へ移します（`BrowserPaneView.FocusFileList`。`UserControl` の `Focus()` は効かず、元のペインに残る）。
ウィンドウの最小サイズは分割の有無と向きで入れ替えます（左右分割1080px・上下分割700px。`SystemParameters.WorkArea` を超えない範囲で丸める）。

## ペイン間のタブ移動

タブはペインをまたいで移動できます。
ドラッグで運ばれたタブは作り直さずインスタンスごと移し（`MainWindowViewModel.MoveTabToPane`）、移動元が空になる場合と移動先が上限の場合は受け付けません。

## 構成の保存と復元

タブ構成・分割状態は settings.json に保存し、起動時に復元します（`AppSettings.Panes` / `IsSplitViewEnabled` / `SplitOrientation` / `SplitRatio` / `ActivePaneIndex`。保存するのはパスとAll Filesモードだけで、検索語と戻る/進む履歴は保存しません）。**一覧を読み込むのは各ペインで表示するタブだけ**で、残りは移動先を控えるだけにして（`BrowserTabViewModel.PrepareDeferredRestore`）初めて表示するとき（`OnActivated` → `TryConsumePendingRestore`）に読み込みます —— 起動時に全タブぶんのキャッシュ読み・ファイルシステム列挙・キャッシュ書き込みが一斉に走ると、SQLiteの書き込み待ちとスレッドプールの飽和でアプリ全体が固まるためです。
遅延中のタブは存在確認もしないので（切断中のNASでは1タブあたり最大2秒UIスレッドが止まる）、移動先が消えていた場合の寄せ直しも初回表示のときに行います。
遅延中のタブへの `NavigateTo` は控えてある移動先を差し替えるだけ、`RefreshCurrentFolder` は何もしません（どちらも初回表示でまとめて反映されます）。
復元は**購読状態が確定してから1回だけ**行うため（起動直後は未確定）、`MainWindow.ApplyPlusFeatures()` から `MainWindowViewModel.RestorePanes(isPlusActive)` を呼びます。
ただし確定（パッケージ実行ではStoreへの問い合わせで1秒前後）を待つと一覧の表示がそのぶん遅れるため、**起動直後は前回の起動で確定した購読状態（`AppSettings.LastKnownPlusActive`）を仮の状態として**画面を組み立て・復元し（`MainWindow` のコンストラクタ。課金状況の表示だけは確定まで出さない）、確定後に食い違っていれば直します。
前回Plusで今回未購読だった場合は `UndoPaneRestore()` で1画面・1タブ（最初のルート）に戻し、保存済みの構成には触れない状態へ戻します（購読の開始・終了の直後だけ一瞬違う見た目になるのは許容している）。
Storeへの問い合わせが失敗したときは未購読と見なさず、仮の状態を保ちます（`StoreLicenseService.ApplyQueryResult`。非パッケージ実行は未購入で確定）。
未購読の間は復元せず、保存済みの内容にも触れません —— 復元前の保存は読み込んだ内容をそのまま書き戻すので（`BuildPaneStates()` 等）、未購読で使っている間にタブ構成が消えることはありません。
ルートが消えている等で移動できなかったタブは最初のルートへ寄せ、それも無理なら（最後の1つを除いて）取り除きます。
保存済みのタブ構成がある場合、起動時の最初のタブも最初のルートへの移動を控えるだけにし（`InitializeRootFolders` の `_defersInitialNavigation`）、`RestorePanes` で読み込みます（未購読で復元しない場合もそこで最初のルートを読み込む）—— 先にルートを読んでから復元先へ移り直すと、ルートぶんのキャッシュ読み・列挙・書き込みが丸ごと無駄になるためです。

設定の保存でタブを最初のルートへ寄せ直すのは、その変更でルートの配下から外れたタブだけです（アドレス欄からはルート外も開けるため、ルート外というだけでは動かさない。`ApplyRootPaths`）。

## 複数タブ

複数タブはPlus機能です。
タブ列（`Views/BrowserPaneView.Tabs.cs`）は未購読の間は表示せず、ショートカット（`Ctrl+T` / `Ctrl+W` / `Ctrl+Shift+T` / `Ctrl+Tab` / `Ctrl+1`〜`9`。`MainWindow.MainWindow_PreviewKeyDown` がウィンドウ側で拾い、アクティブなペインへ渡す）も受け付けません。
1ペインの上限は20タブ（`BrowserPaneViewModel.MaxTabCount`）で、1画面のときは最後の1つを閉じられません（✕ボタンも出しません。`ShowsTabCloseButton`）。
2画面のときだけ最後の1つも閉じられ、そのときはタブを残る側へ移さずペインごと畳みます（`BrowserPaneView.CloseTab` → `IBrowserPaneHost.ClosePane(pane, moveTabs: false)`。タブを閉じる操作はすべてこの `CloseTab` を通します）。
閉じたタブは最大10件ぶんの状態（`ClosedTabState`）をメモリ上に控えて `Ctrl+Shift+T` で開き直します（settings.json には保存しません）。
フォルダが無くなっていて開けないものは捨てて、その前に閉じたタブを開き直します（空のタブを残さない）。
戻る/進むも同じく、開けない履歴は捨ててその先の開けるところまで進みます。
新しいタブ・複製も、開けると分かってからタブ列へ足します（`OpenTab` / `DuplicateTab` は開けなければ `null`）。
行き先を指定しない `Ctrl+T` と画面の分割だけは、いまのフォルダが無くなっていれば最初のルートを開きます。
