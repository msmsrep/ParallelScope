using System.IO;
using System.Threading;
using ParallelScope.Data;
using ParallelScope.Utilities;

namespace ParallelScope.ViewModels;

/// <summary>キャッシュからの即時表示と、ファイルシステムからのバックグラウンド更新に関する処理。</summary>
public partial class BrowserTabViewModel
{
    /// <summary>DBキャッシュから即座に一覧を表示し、その後キャッシュ済みフォルダサイズの反映をリクエストする。</summary>
    private async Task LoadFromCacheAsync(string folderPath, int navigationVersion)
    {
        List<CachedFileSystemEntry> cachedEntries;
        List<FileItemViewModel> cachedItems;

        try
        {
            // 除外パス追加直後は、次のスキャンで掃除されるまで除外対象がキャッシュに残っているため、表示前に弾く。
            // ViewModelの生成もここ（バックグラウンド）で済ませる —— 数万件のフォルダでは
            // 生成そのものがUIスレッドの停止時間になるため、UIスレッドには出来上がった一覧だけを渡す
            (cachedEntries, cachedItems) = await _host.BackgroundGate.RunAsync(() =>
            {
                var entries = _host.FileCacheRepository.GetEntriesByParentPath(folderPath)
                    .Where(x => !_host.IsExcludedNormalizedPath(x.FullPath))
                    .ToList();
                return (entries, ToViewModels(entries).ToList());
            });
        }
        catch
        {
            return;
        }

        if (navigationVersion != Volatile.Read(ref _navigationVersion) || !PathNormalizer.AreSame(CurrentPath, folderPath))
        {
            return;
        }

        _host.UiContext.Post(_ =>
        {
            if (navigationVersion != Volatile.Read(ref _navigationVersion) || !PathNormalizer.AreSame(CurrentPath, folderPath))
            {
                return;
            }

            // ライブの一覧を先に出しているなら、それより古いかもしれないキャッシュの内容へは戻さない
            if (_liveAppliedNavigationVersion == navigationVersion)
            {
                return;
            }

            UpdateCurrentDirectoryItems(cachedItems);

            // ライブ更新側（RefreshFromFileSystemInBackground）が、無変化なら一覧の作り直しを
            // 省けるよう、表示に使った内容を控える。ライブ更新が既に終わっていれば使われないので捨てる ——
            // 確かめてから書くと、その間に終わったライブ更新が控えを見落とし、全件ぶんのパスが次の移動まで残る。
            // 書いてから確かめ、ライブ更新側も書いてから読む（どちらもフェンス付き）ので、必ずどちらかが捨てる
            var applied = new AppliedCache(navigationVersion, cachedEntries);
            Interlocked.Exchange(ref _appliedCache, applied);
            if (Volatile.Read(ref _refreshFinishedNavigationVersion) == navigationVersion)
            {
                Interlocked.CompareExchange(ref _appliedCache, null, applied);
            }

            // キャッシュサイズ適用をリクエスト（統合）
            _folderSizeCoalescer.Request((folderPath, cachedEntries, navigationVersion));
        }, null);
    }

    /// <summary>
    /// 仮想ノード（Folders / Favorites / Frequently Used）表示用に、対応するフォルダ群を
    /// フォルダ行として一覧化する（合計サイズはキャッシュから集計）。
    /// </summary>
    private async Task LoadVirtualFolderListingAsync(string virtualPath, int navigationVersion)
    {
        var rootPaths = _host.GetTraversalPaths(virtualPath);

        List<FileItemViewModel> rootItems;
        try
        {
            rootItems = await _host.BackgroundGate.RunAsync(() =>
            {
                var cachedTotalSizes = _host.FileCacheRepository.GetCachedTotalSizesUnderPaths(rootPaths);
                return rootPaths
                    .Select(rootPath =>
                    {
                        long? totalSize = cachedTotalSizes.TryGetValue(rootPath, out var size) && size > 0 ? size : null;
                        var name = Path.GetFileName(rootPath);
                        if (string.IsNullOrWhiteSpace(name))
                        {
                            name = rootPath;
                        }

                        // FullPath は Location + Name から再構成されるため、Path.GetDirectoryName では
                        // 復元できないルート（ドライブルートやUNC共有ルート）でも rootPath に戻るよう、
                        // rootPath から Name を除いた前半をそのまま Location として渡す。
                        // 更新日時はライブFSアクセスなしでは取得できない（切断中のNASでブロックしうる）ため
                        // MinValue（空表示）にする
                        return new FileItemViewModel(
                            rootPath,
                            name,
                            DateTime.MinValue,
                            totalSize,
                            location: rootPath[..^name.Length]);
                    })
                    .ToList();
            });
        }
        catch
        {
            return;
        }

        if (navigationVersion != Volatile.Read(ref _navigationVersion) || !PathNormalizer.AreSame(CurrentPath, virtualPath))
        {
            return;
        }

        _host.UiContext.Post(_ =>
        {
            if (navigationVersion != Volatile.Read(ref _navigationVersion) || !PathNormalizer.AreSame(CurrentPath, virtualPath))
            {
                return;
            }

            UpdateCurrentDirectoryItems(rootItems);
        }, null);
    }

    /// <summary>実際のファイルシステムを読み取ってキャッシュを置き換え、画面へ反映する。</summary>
    private async Task RefreshFromFileSystemInBackground(string folderPath, int navigationVersion)
    {
        try
        {
            await RefreshFromFileSystemCoreAsync(folderPath, navigationVersion);
        }
        finally
        {
            // 控えてある表示内容はもう比べないので捨てる（古い番号の処理は新しい控えに触れない）
            // 書いてから控えを読む順を崩さないよう、フェンス付きで書く（キャッシュ表示側と対になっている）
            Interlocked.Exchange(ref _refreshFinishedNavigationVersion, navigationVersion);
            if (Volatile.Read(ref _appliedCache) is { } applied && applied.NavigationVersion <= navigationVersion)
            {
                Interlocked.CompareExchange(ref _appliedCache, null, applied);
            }
        }
    }

    private async Task RefreshFromFileSystemCoreAsync(string folderPath, int navigationVersion)
    {
        List<CachedFileSystemEntry>? liveEntries;

        try
        {
            // 列挙は専用のゲートで行う（応答しないNASがキャッシュ読みの枠を塞がないように）。
            // つながらないと分かっているボリュームは列挙しない —— 枠の空き待ちの間に分かった場合も含めて、
            // 列挙を始める直前に確かめる（SMBのタイムアウトまで枠とスレッドを握らせないため）
            liveEntries = await _host.FileSystemGate.RunAsync(() =>
                VolumeAvailabilityTracker.Shared.IsUnreachable(folderPath) ? null : _host.ReadEntriesFromFileSystem(folderPath));
        }
        catch
        {
            // 列挙失敗（NASの瞬断等）時はキャッシュ由来の表示を維持し、キャッシュも書き換えない
            // （ここで続行すると空一覧の表示とキャッシュの空上書きにつながる）。
            // ボリュームごと見えなくなっていれば控え、以後の移動で問い合わせずに済むようにする
            VolumeAvailabilityTracker.Shared.ReportFailure(folderPath);
            return;
        }

        if (liveEntries is null)
        {
            return;
        }

        bool cacheChanged;
        try
        {
            cacheChanged = await _host.BackgroundGate.RunAsync(() => _host.FileCacheRepository.ReplaceEntriesByParentPath(folderPath, liveEntries));
        }
        catch
        {
            // キャッシュ保存失敗時でも画面更新は継続する
            cacheChanged = true;
        }

        if (cacheChanged)
        {
            // 索引はキャッシュDBの写しなので、書き換えたフォルダは検索時に引き直させる
            _host.OnCachedFolderChanged(folderPath);
        }

        if (navigationVersion != Volatile.Read(ref _navigationVersion) || !PathNormalizer.AreSame(CurrentPath, folderPath))
        {
            return;
        }

        List<FileItemViewModel>? liveItems;
        try
        {
            // ViewModelの生成はバックグラウンドで済ませる（UIスレッドの停止時間を減らすため）。
            // 表示に使ったキャッシュと内容が同じなら、作り直しても結果は同じ。数万件のViewModel生成・差分適用・
            // フォルダサイズ集計を丸ごと省く（フォルダ移動のたびに同じ内容で2回作り直していたのを1回にする）
            liveItems = await _host.BackgroundGate.RunAsync(() =>
            {
                var applied = Volatile.Read(ref _appliedCache);
                return applied is not null
                    && applied.NavigationVersion == navigationVersion
                    && FileCacheRepository.AreEntriesEquivalent(folderPath, applied.Entries, liveEntries)
                        ? null
                        : ToViewModels(liveEntries).ToList();
            });
        }
        catch
        {
            return;
        }

        if (liveItems is null)
        {
            return;
        }

        _host.UiContext.Post(_ =>
        {
            if (navigationVersion != Volatile.Read(ref _navigationVersion) || !PathNormalizer.AreSame(CurrentPath, folderPath))
            {
                return;
            }

            _liveAppliedNavigationVersion = navigationVersion;
            UpdateCurrentDirectoryItems(liveItems);
            // キャッシュサイズ適用をリクエスト（統合）
            _folderSizeCoalescer.Request((folderPath, liveEntries, navigationVersion));
        }, null);
    }

    /// <summary>フォルダ一覧に、キャッシュから集計した子フォルダ合計サイズを反映する（変化があった項目のみ更新）。</summary>
    private async Task ApplyCachedFolderSizesInBackground(string folderPath, IReadOnlyCollection<CachedFileSystemEntry> entries, int navigationVersion)
    {
        var folderEntries = entries
            .Where(x => x.IsFolder)
            .ToList();

        if (folderEntries.Count == 0)
        {
            return;
        }

        // キャッシュから取得するフォルダパスのみ抽出
        var folderPaths = folderEntries.Select(x => x.FullPath).ToList();

        Dictionary<string, long> cachedFolderSizes;
        try
        {
            cachedFolderSizes = await _host.BackgroundGate.RunAsync(() => _host.FileCacheRepository.GetCachedFolderTotalSizes(folderPath, folderPaths));
        }
        catch
        {
            return;
        }

        // キャッシュが取得できなかったか、全フォルダがサイズ情報を持たない場合はスキップ
        if (cachedFolderSizes.Count == 0)
        {
            return;
        }

        // ナビゲーションの確認: 別のフォルダに移動していないか
        if (navigationVersion != Volatile.Read(ref _navigationVersion) || !PathNormalizer.AreSame(CurrentPath, folderPath))
        {
            return;
        }

        _host.UiContext.Post(_ =>
        {
            if (navigationVersion != Volatile.Read(ref _navigationVersion) || !PathNormalizer.AreSame(CurrentPath, folderPath))
            {
                return;
            }

            // バイト数で比較して、実際に変わったフォルダのみ更新（不要な再描画を完全に防止）。
            // フラット表示モード中は表示中の FileItems にフォルダ行が無いため、
            // 直下一覧の基準データ（_currentDirectoryItems）側にも反映しておく
            // （モード解除時に古いサイズが一瞬表示されるのを防ぐ）。
            // 対象は folderPath 直下のフォルダ行のみなので名前で一意に引ける
            // （FullPath は保持されず都度生成のため、FullPath比較の線形探索より速く、文字列生成も避けられる）。
            // フラット表示中の FileItems はフォルダ行を含まない（検索中もファイルのみ）ため、
            // 数十万行になりうる表示一覧のUIスレッドでの走査を丸ごと省く
            var visibleFolderByName = IsFlatFileViewEnabled
                ? new Dictionary<string, FileItemViewModel>(StringComparer.OrdinalIgnoreCase)
                : BuildDirectChildFolderLookup(FileItems, folderPath);
            var baseFolderByName = BuildDirectChildFolderLookup(_currentDirectoryItems, folderPath);

            foreach (var folderEntry in folderEntries)
            {
                if (cachedFolderSizes.TryGetValue(folderEntry.FullPath, out var cachedSize))
                {
                    ApplyFolderSizeIfChanged(visibleFolderByName.GetValueOrDefault(folderEntry.Name), cachedSize);
                    ApplyFolderSizeIfChanged(baseFolderByName.GetValueOrDefault(folderEntry.Name), cachedSize);
                }
            }
        }, null);
    }

    /// <summary>parentPath 直下のフォルダ行を、フォルダ名で引けるようにマップ化する。</summary>
    private static Dictionary<string, FileItemViewModel> BuildDirectChildFolderLookup(
        IEnumerable<FileItemViewModel> items, string parentPath)
    {
        var result = new Dictionary<string, FileItemViewModel>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            if (item.IsFolder && string.Equals(item.Location, parentPath, StringComparison.OrdinalIgnoreCase))
            {
                result.TryAdd(item.Name, item);
            }
        }

        return result;
    }

    private static void ApplyFolderSizeIfChanged(FileItemViewModel? item, long cachedSize)
    {
        // バイト数が実際に変わった場合のみ更新。0は「サイズ不明」と同じ空表示（null）に寄せる
        if (item != null && item.IsFolder && (item.SizeBytes ?? 0) != cachedSize)
        {
            item.SizeBytes = cachedSize > 0 ? cachedSize : null;
        }
    }
}
