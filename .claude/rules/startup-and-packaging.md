---
paths:
  - "App.xaml.cs"
  - "MainWindow.xaml.cs"
  - "Services/**/*.cs"
  - "Utilities/AppDataPathProvider.cs"
  - "Utilities/AppVersionProvider.cs"
  - "AppxManifest.xml"
  - "ParallelScope.csproj"
  - "scripts/build-msix.ps1"
---

# 起動・アプリデータ・MSIX

## 起動時の先読み

起動時の準備は App の生成直後に裏で始めます（`Services/StartupPreload`）。
キャッシュDB（`FileCacheRepository` の生成と、最初の一覧・ツリー表示のEFクエリの下準備 `WarmUpQueries`）・settings.json の読み込み・Storeのライセンス確認を、App.xaml（Fluentテーマ）と `MainWindow` のXAML読み込みと並行させ、`MainWindowViewModel()` / `MainWindow` は出来上がったものを受け取るだけにしています（`TakeFileCacheRepository` / `TakeSettings` / `TakeStoreLicenseService`。例外は受け取り側で投げ直されるので、失敗時の挙動は従来と同じ）。
特に**MSIX（パッケージ実行）では `StoreContext` の初期化が呼び出し元のスレッドを約0.5秒止める**ため、UIスレッドで行うとそのぶん初回描画が遅れていました。
ライセンスの問い合わせ結果は `StoreLicenseService.StartPrefetch` が裏で取っておき、`RefreshLicenseAsync`（`MainWindow_Loaded`）で受け取るまではプロパティへ反映しません（ペインの組み立て中に購読状態が変わらないようにするため）。
発行はReadyToRunですが、`PublishReadyToRunComposite` はコールド起動が3倍以上遅くなる（136MBの単一イメージの読み込み）ため使いません。
また、R2Rの中間出力（`obj\Release\...\R2R`）は設定を変えても再利用され、別形式のDLLが混ざると起動直後に落ちるため、`scripts/build-msix.ps1` は発行前に毎回消しています。

## MSIXパッケージング

MSIXパッケージング。
リポジトリルートの `AppxManifest.xml`（`Identity/Name = msmsrep.ParallelScope`）は、MSIXパッケージングと、実行時のバージョン取得元（`AppVersionProvider`）の両方に使われます。
アプリは非パッケージ実行（開発時/F5）とパッケージ実行の両方を想定しています。
ビルド済みの `.msix` はバージョンごとに `MSIX/verX.Y.Z.W/` 配下にアーカイブされます（`.gitignore` 対象で、ビルド成果物には含まれません）。
MSIXの作成は `scripts/build-msix.ps1`（winapp CLI を使い、Release発行→パッケージ化→署名→`MSIX/verX.Y.Z.W/` への配置まで行う。バージョンは `AppxManifest.xml` から読む）で行います。
署名には環境変数 `PARALLELSCOPE_CERT_PASSWORD` が必要で、ストア提出用は `-NoSign` で未署名のまま作ります。

## AppDataPathProvider

`AppDataPathProvider`: アプリデータフォルダの解決。
`Environment.ProcessPath` に `\WindowsApps\` が含まれるかで `%LOCALAPPDATA%\ParallelScope` とMSIXの `WindowsApps\...\LocalState` パスを切り替えます。
DEBUGビルドに限り、環境変数 `PARALLELSCOPE_DATA_DIR` があればそちらを使います（UIテスト用）。

## AppVersionProvider

`AppVersionProvider`: `AppxManifest.xml`（csprojの設定によりexeと同じフォルダにコピーされる）の `Identity/@Version` を読み取り、ウィンドウタイトルにバージョンを表示するために使います。
