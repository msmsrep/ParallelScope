# CLAUDE.md

ParallelScope は、複数のルートフォルダを登録して横断的にブラウズ・検索できる Windows デスクトップアプリです（WPF, `net10.0-windows10.0.19041.0`）。ローカルの SQLite キャッシュから即座に表示し、バックグラウンドでファイルシステムを読み直してキャッシュを最新に保ちます。

このファイルには全体に関わる決まりだけを書いています。機能ごとの設計・落とし穴は `.claude/rules/*.md` にあり、対象ファイルを読み書きしたときに自動で読み込まれます。設計を変えたら、該当するルールも同じ変更の中で更新してください。

## コマンド

```powershell
dotnet build ParallelScope.csproj
dotnet run --project ParallelScope.csproj
dotnet test Tests/ParallelScope.Tests/ParallelScope.Tests.csproj
dotnet test Tests/ParallelScope.Tests/ParallelScope.Tests.csproj --filter "FullyQualifiedName~SearchTests"
pwsh scripts/ui-tests/Run-UiTests.ps1                        # 全シナリオ（2分弱）
pwsh scripts/ui-tests/Run-UiTests.ps1 -NoBuild -Filter Tabs  # シナリオを絞る
```

マイグレーション（ローカルツール `dotnet-ef`。追加したら `FileCacheRepository.LatestMigrationId` も更新する）:

```powershell
dotnet tool restore
dotnet dotnet-ef migrations add <MigrationName>
```

MSIXの作成は `scripts/build-msix.ps1` で行います（`.claude/rules/startup-and-packaging.md`）。

## 変更の検証

- `dotnet build` が0警告・0エラーであることと、`dotnet test` が通ることを確認します。
- UIや操作に関わる変更では、UIテストも流し、必要ならシナリオを足します。UIテストは実際のマウス・キーボード入力を使うため、PCを触れない状態で流す必要があります。
- WPFアプリのため、ブラウザベースのプレビューは使えません。ビルドしたexeは `bin/Debug/net10.0-windows10.0.19041.0/win-x64/ParallelScope.exe` にあります。
- 単体テストの対象はUIに依存しない層（`Utilities/`・`Data/`・`Services/`・`ViewModels/`）で、ウィンドウやペインのコードビハインドはUIテストで確かめます。
- `MainWindowViewModel` を生成するテストクラスは `TestSupport/ShellTestBase` を継承し、`[Collection(SharedStateCollection.Name)]` を付けます（静的な状態を共有するため）。
- どちらのテストも実際の設定・キャッシュDBには触れません。DEBUGビルドは環境変数 `PARALLELSCOPE_DATA_DIR` でアプリデータの置き場を差し替えられるので、手元で動かして試すときも使ってください。
- テストの範囲と書き方は `Tests/README.md`、`scripts/ui-tests/README.md` を参照してください。

## 全体構成

- **MVVM・DIコンテナ不使用。** ViewModelやリポジトリはコンストラクタ内で直接 `new` します（起動時だけは `Services/StartupPreload` が裏で先に生成したものを受け取る）。DIフレームワークは導入しないでください。
- **ViewModelは3層。** `MainWindowViewModel`（シェル: 設定・キャッシュDB・お気に入り・スキャン）→ `BrowserPaneViewModel`（ペイン: タブの束とフォルダツリー）→ `BrowserTabViewModel`（タブ: 現在パス・履歴・検索・一覧）。タブはシェルの状態を複製せず、`IBrowserTabHost` 経由で借ります。画面からは `MainWindowViewModel` を見れば、アクティブタブへ委譲されます。
- **画面は `MainWindow` と `Views/BrowserPaneView`。** 2画面ではペインが2つ並ぶため、表示に紐づく状態はすべてペインのインスタンス側に置きます。
- **主要なクラスは責務ごとのpartialに分かれています**（`MainWindowViewModel.*.cs`、`BrowserTabViewModel.*.cs`、`BrowserPaneView.*.cs`、`MainWindow.*.cs` など）。挙動を追うときは横断してgrepしてください。

## 全体で守ること

- **UIスレッドを止めない。** ファイルシステムの列挙、キャッシュの読み書き、`FileItemViewModel` の生成はバックグラウンドで済ませ、UIスレッドには出来上がった `List` を渡してコレクションごと差し替えます。数万件のフォルダを前提にしてください。
- **タブの背景処理は `Task.Run` を直接使わずゲートを通す。** キャッシュ関連は `IBrowserTabHost.BackgroundGate`、ファイルシステムの列挙は `FileSystemGate` です。切断中のNASが枠を握ってもキャッシュ表示を待たせないために分けてあります。
- **連続する要求の統合には `SingleFlightCoalescer<TRequest>` を使う。** `_isRunning` / `_pending*` のようなフラグの組を自前で実装しないでください。
- **切断中のNASを前提にする。** ファイルシステムへ問い合わせる前に `VolumeAvailabilityTracker.IsUnreachable` を確かめ、失敗したら `ReportFailure` で知らせます。UIスレッドからの存在確認は `DirectoryAvailabilityChecker` を使います。
- **「あるフォルダ配下か」の絞り込みに `FullPath LIKE 'プレフィックス%'` を使わない。** インデックスが効かず全件スキャンになるため、`FileCacheRepository.BuildPathPrefixFilter` を使います。
- **設定を増やすときは** `AppSettings` にプロパティを足し、`MainWindowViewModel.Settings.cs` の `SaveSettings()` に反映します。列キー（`FileListColumns`）やツリーのノードキー（`TreeNodes`）は settings.json に保存されるため、リネームできません。
- **UIの文言は `UiTextResources` の英日両方に同じキーで足す。** XAMLからは `{loc:Loc キー}`、コードからは `UiText.Get` / `UiText.Format` で引きます。
- **押す・読むUI要素を足したら `AutomationProperties.AutomationId` を付ける**（アイコンだけのボタンには `AutomationProperties.Name` も）。
- **Plus機能**は、複数タブ・2画面・正規表現検索・ファイル名索引・CSV出力・列のカスタマイズ・ツリーの開閉と最上位ノードのカスタマイズです。未購読の間は使えないようにしつつ、保存済みの設定は消さないでください。DEBUGビルドでは環境変数 `PARALLELSCOPE_DEBUG_PLUS=1` で購読済みとして動きます。
- **`Utilities/` の既存ユーティリティを再利用する。** パスの正規化・比較は `PathNormalizer`、大文字小文字の整えは `PathCasingResolver`、名前の照合は `NameSearchPattern` / `NameSearchMatcher`、サイズ表示は `FileSizeFormatter`、アプリデータの場所は `AppDataPathProvider` です。

## 規約

- gitのコミットメッセージは日本語・簡潔・命令形です（`git log` 参照）。
- コードコメントは日本語で簡潔に、「何をしているか」ではなく「なぜそうしているか」（非自明な制約・回避策・スレッド/キャンセル周りの落とし穴など）を書きます。
- `memo.md`（`.gitignore` 対象）は開発者の非公式なTODO・ロードマップメモです。予定の把握には使えますが、仕様書としては扱わないでください。
