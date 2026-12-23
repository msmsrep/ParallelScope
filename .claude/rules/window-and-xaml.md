---
paths:
  - "**/*.xaml"
  - "MainWindow*.cs"
  - "SettingsWindow.xaml.cs"
  - "Views/**/*.cs"
---

# ウィンドウ・XAML

## ウィンドウとペインの分担

画面は「ウィンドウ」と「ペイン」に分かれます。
`MainWindow` はメニュー・ウィンドウのライフサイクル・設定画面・スキャンの実行制御だけを持ち、フォルダツリーとファイル一覧（＋その上のナビゲーション欄・検索欄）は `Views/BrowserPaneView`（`UserControl`）が丸ごと担います。
2画面表示ではこのコントロールが2つ並ぶため、**表示に紐づく状態はすべてペインのインスタンス側**に置いてください —— パス→TreeViewItemの対応表（`_treeItemMap`）、ファイル一覧の列見出し・表示/非表示・並び順・列幅、ツリー選択の同期。
ペインは `MainWindow` がコードから生成して `PaneHost` に追加します（XAMLに直接置かないのは2つ目を足せるようにするため）。
スキャンはアプリ全体で1本に統合されているので、ツリーのコンテキストメニューからの個別スキャンはペインが `IBrowserPaneHost` 経由でウィンドウへ委ねます。

## 自前描画のタイトルバー

タイトルバーは自前描画で、そこにメニューを載せています（メニュー専用の行をなくして縦幅を稼ぐため）。
WPFにはタイトルバーへ内容を差し込むAPIが無いので、`MainWindow.xaml` の `WindowChrome`（`CaptionHeight="36"`、`UseAeroCaptionButtons="False"`）で非クライアント領域をクライアント側へ取り込み、タイトルバー行に「メニュー / アプリ名＋バージョン / 最小化・最大化・閉じる」を並べています。
決まりごと: ①タイトルバー行の `Height` は `CaptionHeight` と必ず揃える（ドラッグ・ダブルクリックの当たり判定になる）、②そこに置くコントロールには `WindowChrome.IsHitTestVisibleInChrome="True"` を付ける（付けないとドラッグ領域に吸われて押せない）、③最大化するとクライアント領域が画面外へはみ出すため `MainWindow.TitleBar.cs` が `WM_GETMINMAXINFO` を捕まえて作業領域ぴったりに補正しています。**メニューは `Menu`/`MenuItem` ではなくボタン＋`ContextMenu`** です —— FluentテーマのトップレベルのMenuItemは内側の余白が固定（枠4px＋内容10px）で50px前後の高さを要求し、36pxのタイトルバーに置くと文字が数pxに潰れて読めなくなるためです（ドロップダウン側は通常のMenuItemなのでそのまま使えます）。
Windows 11のスナップレイアウト（最大化ボタンのホバー）は未対応です。

## AutomationId

UIテストは要素をAutomationIdで指定するため、押す・読む要素を足したら `AutomationProperties.AutomationId`（アイコンだけのボタンには `AutomationProperties.Name` も）を付けてください。
ツリー項目・タブ・一覧の行は `AutomationProperties.Name` を表示名にバインドしてあります（無いとViewModelの型名が出る）。
2画面では同じIDが2組並ぶため、ペインには位置で `Pane0` / `Pane1` を付けています（`MainWindow.SplitView.cs`）。
