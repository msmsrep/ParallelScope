---
paths:
  - "**/*.xaml"
  - "SettingsWindow.xaml.cs"
  - "Utilities/UiText*.cs"
  - "Utilities/AppLanguage.cs"
  - "Utilities/AppTheme.cs"
---

# 表示言語と配色テーマ

## 言語の切り替え

表示言語は英語と日本語の2つで、切り替えは即時反映です（配色テーマと同じく設定画面の選択でその場で適用・保存され、Saveボタンは経由しません。無料版でも使えます）。
`{loc:Loc ...}` はバインディングを返すため、言語を切り替えると `UiText.Source` のインデクサー変更通知で画面上の文字列が貼り替わります。
バインディングで追わない箇所だけ `AppLanguage.Changed` を購読して組み立て直しています — ファイル一覧の列見出し（`DataGridColumn` は表示ツリーの外のため `BrowserPaneView.ApplyFileListColumnHeaders`）、設定画面の列名と購入ボタンの金額（`SettingsWindow.AppLanguage_Changed`）、ツリーの仮想ノード・「読み込み中...」ダミーの表示名（`FolderItemViewModel.RefreshLocalizedDisplayName`。表示名の元になった対訳表キーを控えておき引き直します）。
なお、ファイル一覧のType列はWindowsシェルが返す文字列なのでOSの言語に従い、CSV出力のヘッダーは機械可読な列キーとして英語のままです。

## UiText / UiTextResources / LocExtension

`UiText` / `UiTextResources` / `LocExtension`: UI文字列のローカライズ。
対訳表は `UiTextResources` の英日2つの `Dictionary`（resxやサテライトアセンブリは使っていません）で、コードからは `UiText.Get(key)` / `UiText.Format(key, args)`、XAMLからは `{loc:Loc キー}`（`xmlns:loc="clr-namespace:ParallelScope.Utilities"`）で引きます。
文言を足すときは英日の両方に同じキーで追加してください（キーとプレースホルダーの一致は単体テストで検証しています）。

## AppLanguage / AppLanguageSetting

`AppLanguage` / `AppLanguageSetting`: 表示言語設定（System/English/Japanese）の解釈と適用。
`System` はOSの表示言語（クラス初期化時に控えた `CurrentUICulture`）で解決します。
`Apply` は `CultureInfo.DefaultThreadCurrentUICulture` も切り替えるため、WPF自身のリソース（TextBoxの右クリックメニュー等）も追従します。

## AppTheme / AppThemeSetting

`AppTheme` / `AppThemeSetting`: 配色テーマ設定（System/Light/Dark）の解釈と、`Application.ThemeMode` へのアプリ全体への適用。
`ThemeMode` は実験的APIのため、この中で診断 `WPF0001` を抑止しています。
