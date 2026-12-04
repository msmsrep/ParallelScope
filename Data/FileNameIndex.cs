using System.Diagnostics;
using System.Threading;
using ParallelScope.Utilities;

namespace ParallelScope.Data;

/// <summary>
/// 全ファイル/フォルダの名前をメモリに載せ、検索をキャッシュDBを引かずに済ませる索引（Plus機能）。
/// </summary>
/// <remarks>
/// キャッシュDBへの検索は「配下の全行のテーブル本体を読んで名前を判定する」形になるため、
/// ドライブ直下（150万行）では1回あたり数百msかかる。名前だけをメモリに持てば同じ判定が十数msで済む。
/// 名前は1件ずつ string を持たず1本の配列へ詰め、親フォルダのパスは重複排除して別に持つ
/// （150万件でおよそ160MB。1件ずつ string を持つとこの数倍になる）。
/// **格納順は画面の表示順（フォルダが先、次に名前の昇順）**にしてある —— 検索結果を上から順に
/// 流して出せるようにするため。SQLの ORDER BY は全件そろうまで1件も返さないので、
/// 並べ替えを索引側に持たないと「貯まった分から表示する」段階表示が効かない。
/// 索引はキャッシュDBのある時点の写しなので、その後に変わった親フォルダは
/// <see cref="MarkParentChanged"/> で控えておき、検索時にその分だけDBから引き直して混ぜる。
/// </remarks>
public sealed class FileNameIndex
{
    private readonly FileCacheRepository _repository;

    /// <summary>本体をまとめて取り出す単位。この件数ごとに結果を返せるので、段階表示の粒度にもなる。</summary>
    private const int FetchBatchSize = 2_000;

    /// <summary>組み上がった索引一式。差し替えは参照の入れ替え1回で済ませ、読み手が途中の状態を見ないようにする。</summary>
    private sealed record Snapshot(
        char[] PackedNames,
        int[] NameOffsets,
        int[] ParentIds,
        int[] RowIds,
        bool[] IsFolders,
        string[] ParentPaths,
        int EntryCount,
        ChangeLog Changes);

    /// <summary>
    /// 索引の材料を読んだあとに内容が変わった親フォルダ（検索時にここだけDBから引き直す）。
    /// 索引1つにつき1つ持つ —— 作り直しの最中も古い索引は検索に使われ続けるため、
    /// 古い索引の控えと、作りかけの索引の控えを別々に積む必要がある。
    /// </summary>
    private sealed class ChangeLog
    {
        public readonly HashSet<string> ParentPaths = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>控えが <see cref="MaxChangedParentPaths"/> を超えたか（超えた索引は使わない）。</summary>
        public bool Overflowed;

        /// <summary>控えを1件足し、上限を超えたら true を返す。</summary>
        public bool Add(string parentPath)
        {
            ParentPaths.Add(parentPath);
            if (ParentPaths.Count > MaxChangedParentPaths)
            {
                Overflowed = true;
            }

            return Overflowed;
        }
    }

    private Snapshot? _snapshot;

    /// <summary>作りかけの索引の控え（組み立て中でなければ null）。<see cref="_changeGate"/> の内側で読み書きする。</summary>
    private ChangeLog? _buildChanges;

    /// <summary>索引の差し替えと、変更の控えの読み書きをまとめて守るロック。</summary>
    private readonly object _changeGate = new();

    /// <summary>
    /// 変わった親フォルダがこの数を超えたら索引を捨てる。
    /// 引き直しの本数が増えるほど索引の速さが帳消しになるため、作り直しに任せる
    /// （作り直しは次のフルスキャン完了時に走る）。
    /// </summary>
    private const int MaxChangedParentPaths = 200;

    public FileNameIndex(FileCacheRepository repository)
    {
        _repository = repository;
    }

    /// <summary>索引が組み上がっていて検索に使えるか。</summary>
    public bool IsReady => Volatile.Read(ref _snapshot) is not null;

    /// <summary>索引に載っているエントリ数（組み上がっていなければ0）。</summary>
    public int EntryCount => Volatile.Read(ref _snapshot)?.EntryCount ?? 0;

    /// <summary>
    /// 索引を作り直す（バックグラウンドから呼ぶこと。150万件で2秒強かかる）。
    /// 出来上がった索引を差し替えたら true、途中で <see cref="Clear"/> された・別の組み立てに
    /// 追い越された・組み立て中に変更が多すぎた場合・<paramref name="shouldPublish"/> が false を返した場合は
    /// 差し替えずに false を返す。
    /// </summary>
    /// <param name="shouldPublish">
    /// 差し替える直前に（<see cref="Clear"/> と同じロックの内側で）呼び、まだ索引を使う状態かを確かめる。
    /// 呼び出し側が「使う状態か」を確かめてからここで控えを取り始めるまでの間に <see cref="Clear"/> が入ると、
    /// この組み立ては Clear を知らないまま差し替えてしまうため、使う状態かを差し替えの時点で確かめ直させる。
    /// </param>
    /// <remarks>
    /// 変更の控えは読み出しの前から取り始める。読み終えてから控え直すと、読み出し中（150万件で約1秒）に
    /// 書き換わった親フォルダを取りこぼし、次の作り直しまで検索結果が古いままになるため。
    /// 読む前に控え始めた分は、実際には読み出しに間に合っていても引き直すだけなので害はない。
    /// </remarks>
    public bool Build(Func<bool>? shouldPublish = null)
    {
        var changes = new ChangeLog();
        lock (_changeGate)
        {
            _buildChanges = changes;
        }

        Snapshot snapshot;
        try
        {
            var raw = ReadAllEntries();
            var displayOrder = BuildDisplayOrder(raw);
            snapshot = Reorder(raw, displayOrder, changes);
        }
        catch
        {
            lock (_changeGate)
            {
                if (ReferenceEquals(_buildChanges, changes))
                {
                    _buildChanges = null;
                }
            }

            throw;
        }

        lock (_changeGate)
        {
            // 組み立て中に Clear()（機能の無効化など）や別の組み立てが入った場合は、出来上がりを捨てる。
            // ここで差し替えると、無効にしたはずの索引が百数十MBを抱えたまま居座る
            if (!ReferenceEquals(_buildChanges, changes))
            {
                return false;
            }

            _buildChanges = null;
            if (changes.Overflowed || shouldPublish?.Invoke() == false)
            {
                return false;
            }

            Volatile.Write(ref _snapshot, snapshot);
            return true;
        }
    }

    /// <summary>
    /// 並べ替える前の、読み出したままの索引データ。
    /// 名前の連結先だけで150万件80MB規模になるため、この段階から配列で持ち、
    /// 並べ替え時もコピーを増やさずこのインスタンスをそのまま渡す。
    /// </summary>
    private sealed class RawEntries
    {
        public char[] PackedNames = Array.Empty<char>();
        public int[] NameOffsets = Array.Empty<int>();
        public int[] ParentIds = Array.Empty<int>();
        public int[] RowIds = Array.Empty<int>();
        public bool[] IsFolders = Array.Empty<bool>();
        public string[] ParentPaths = Array.Empty<string>();

        /// <summary>読み出した行数（配列は見積もりで確保するため、実際の長さとは一致しない）。</summary>
        public int Count;

        /// <summary><see cref="PackedNames"/> のうち実際に使っている長さ。</summary>
        public int PackedLength;
    }

    /// <summary>
    /// キャッシュDBの全行から、名前（ASCII大文字化して連結）と付随情報を読み出す。
    /// 配列の大きさは事前に数えた見積もりで一度に確保する —— 可変長リストの倍々確保だと、
    /// 150万件では確保のたびに数十MBの旧配列がLOHへ残り、組み立て中のピークが倍以上になる。
    /// </summary>
    private RawEntries ReadAllEntries()
    {
        var (rowCountHint, nameLengthHint) = _repository.GetNameIndexSizeHint();

        var raw = new RawEntries
        {
            PackedNames = new char[Math.Max(1, nameLengthHint)],
            NameOffsets = new int[Math.Max(2, rowCountHint + 1)],
            ParentIds = new int[Math.Max(1, rowCountHint)],
            RowIds = new int[Math.Max(1, rowCountHint)],
            IsFolders = new bool[Math.Max(1, rowCountHint)]
        };

        var parentPaths = new List<string>();
        var parentIdByPath = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var row in _repository.EnumerateNameIndexRows())
        {
            // 見積もりは読み出しの前に数えたものなので、その後に行が増えていれば広げる
            EnsureRowCapacity(raw, raw.Count + 1);
            EnsureNameCapacity(raw, raw.PackedLength + row.Name.Length);

            raw.RowIds[raw.Count] = row.Id;
            raw.IsFolders[raw.Count] = row.IsFolder;

            if (!parentIdByPath.TryGetValue(row.ParentPath, out var parentId))
            {
                parentId = parentPaths.Count;
                parentPaths.Add(row.ParentPath);
                parentIdByPath[row.ParentPath] = parentId;
            }

            raw.ParentIds[raw.Count] = parentId;

            // 比較のたびに畳まずに済むよう、格納時にASCIIの大文字へ寄せておく（NameSearchMatcherと同じ規則）
            foreach (var character in row.Name)
            {
                raw.PackedNames[raw.PackedLength++] = NameSearchMatcher.FoldAscii(character);
            }

            raw.Count++;
            raw.NameOffsets[raw.Count] = raw.PackedLength;
        }

        raw.ParentPaths = parentPaths.ToArray();
        return raw;
    }

    private static void EnsureRowCapacity(RawEntries raw, int required)
    {
        if (required <= raw.RowIds.Length)
        {
            return;
        }

        var capacity = Math.Max(required, raw.RowIds.Length * 2);
        Array.Resize(ref raw.RowIds, capacity);
        Array.Resize(ref raw.IsFolders, capacity);
        Array.Resize(ref raw.ParentIds, capacity);
        Array.Resize(ref raw.NameOffsets, capacity + 1);
    }

    private static void EnsureNameCapacity(RawEntries raw, int required)
    {
        if (required <= raw.PackedNames.Length)
        {
            return;
        }

        Array.Resize(ref raw.PackedNames, Math.Max(required, raw.PackedNames.Length * 2));
    }

    /// <summary>表示順（フォルダが先、次に名前の昇順）へ並べ替える順番を求める。</summary>
    private static int[] BuildDisplayOrder(RawEntries raw)
    {
        var names = raw.PackedNames;
        var offsets = raw.NameOffsets;
        var isFolders = raw.IsFolders;

        var order = new int[raw.Count];
        for (var i = 0; i < order.Length; i++)
        {
            order[i] = i;
        }

        Array.Sort(order, (left, right) =>
        {
            var folderCompare = isFolders[right].CompareTo(isFolders[left]);
            if (folderCompare != 0)
            {
                return folderCompare;
            }

            return names.AsSpan(offsets[left], offsets[left + 1] - offsets[left])
                .SequenceCompareTo(names.AsSpan(offsets[right], offsets[right + 1] - offsets[right]));
        });

        return order;
    }

    /// <summary>求めた順番どおりに詰め直す（走査が連続アクセスになり、そのまま表示順に流せる）。</summary>
    private static Snapshot Reorder(RawEntries raw, int[] displayOrder, ChangeLog changes)
    {
        var count = displayOrder.Length;
        var sourceNames = raw.PackedNames;
        var nameOffsets = raw.NameOffsets;

        // 出来上がりは実際に使っている長さちょうどで確保する（見積もりが多めに出ていても余りを抱えない）
        var sortedNames = new char[raw.PackedLength];
        var sortedOffsets = new int[count + 1];
        var sortedParentIds = new int[count];
        var sortedRowIds = new int[count];
        var sortedIsFolders = new bool[count];

        var position = 0;
        for (var i = 0; i < count; i++)
        {
            var source = displayOrder[i];
            var start = nameOffsets[source];
            var length = nameOffsets[source + 1] - start;

            Array.Copy(sourceNames, start, sortedNames, position, length);
            position += length;

            sortedOffsets[i + 1] = position;
            sortedParentIds[i] = raw.ParentIds[source];
            sortedRowIds[i] = raw.RowIds[source];
            sortedIsFolders[i] = raw.IsFolders[source];
        }

        return new Snapshot(sortedNames, sortedOffsets, sortedParentIds, sortedRowIds, sortedIsFolders, raw.ParentPaths, count, changes);
    }

    /// <summary>索引を捨ててメモリを返す（機能を無効にしたとき・購読が切れたとき）。</summary>
    /// <remarks>組み立て中の索引も、出来上がっても差し替えないようにする。</remarks>
    public void Clear()
    {
        lock (_changeGate)
        {
            Volatile.Write(ref _snapshot, null);
            _buildChanges = null;
        }
    }

    /// <summary>
    /// 指定した親フォルダの内容がキャッシュDB側で変わったことを控える。
    /// 控えた親フォルダは検索時にDBから引き直すので、索引が古いままでも結果は最新になる。
    /// </summary>
    public void MarkParentChanged(string parentPath)
    {
        if (string.IsNullOrWhiteSpace(parentPath))
        {
            return;
        }

        var normalized = PathNormalizer.Normalize(parentPath);

        lock (_changeGate)
        {
            // 引き直す本数が多くなりすぎたら索引をやめる（次のフルスキャン完了時に作り直される）。
            // 作りかけの索引は組み立ての最後に Overflowed を見て捨てるので、ここでは控えるだけでよい
            if (_snapshot is { } snapshot && snapshot.Changes.Add(normalized))
            {
                Volatile.Write(ref _snapshot, null);
            }

            _buildChanges?.Add(normalized);
        }
    }

    /// <summary>
    /// 指定パス配下から、名前に検索語を含むエントリを索引で探す。
    /// 索引が無ければ null を返すので、呼び出し側はキャッシュDBへの検索に切り替えること。
    /// </summary>
    /// <remarks>
    /// 結果は表示順のまま少しずつ返す（全件そろうのを待たない）。呼び出し側の段階表示が
    /// 最初のひとまとまりをすぐ画面へ出せるようにするため。
    /// </remarks>
    /// <param name="shouldAbort">
    /// 途中で打ち切るかを返す（次の入力が来た等）。真になったら、その時点までの結果で列挙を終える。
    /// ヒットが少ない検索語では全件を走査し終えるまで1件も返らないため、走査の途中でも確かめる。
    /// </param>
    public IEnumerable<CachedFileSystemEntry>? SearchUnderPath(string rootPath, NameSearchPattern pattern, Func<bool>? shouldAbort = null)
    {
        var snapshot = Volatile.Read(ref _snapshot);
        return snapshot is null ? null : EnumerateMatches(snapshot, rootPath, pattern, shouldAbort);
    }

    /// <summary>走査中に打ち切りを確かめる間隔（件数）。部分一致なら数百μs、正規表現でも数ms程度ぶん。</summary>
    private const int AbortCheckInterval = 16_384;

    /// <summary>正規表現は1件の照合が長引きうるため、件数とは別に時間でも打ち切りを確かめる間隔（ms）。</summary>
    internal const int RegexAbortCheckMilliseconds = 50;

    private IEnumerable<CachedFileSystemEntry> EnumerateMatches(
        Snapshot snapshot, string rootPath, NameSearchPattern pattern, Func<bool>? shouldAbort)
    {
        var normalizedRoot = PathNormalizer.Normalize(rootPath);
        var rootPrefix = PathNormalizer.WithTrailingSeparator(normalizedRoot);

        string[] changedParentPaths;
        lock (_changeGate)
        {
            changedParentPaths = snapshot.Changes.ParentPaths.ToArray();
        }

        var changedLookup = changedParentPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 親フォルダ単位で「探す対象か」を先に決めておく（1件ごとにパスを判定すると
        // 150万回の文字列比較になるが、親フォルダ単位なら20万回強で済む）
        var searchable = new bool[snapshot.ParentPaths.Length];
        for (var parentId = 0; parentId < searchable.Length; parentId++)
        {
            var parentPath = snapshot.ParentPaths[parentId];
            searchable[parentId] = IsUnderRoot(parentPath, normalizedRoot, rootPrefix)
                && !changedLookup.Contains(parentPath);
        }

        // 索引を作ったあとに変わった親フォルダはDBから引き直し、索引側と同じ並びに揃えて混ぜる
        var trace = SearchPerfTrace.Current;
        var changedReadStarted = Stopwatch.GetTimestamp();
        var changedEntries = ReadChangedParents(changedParentPaths, normalizedRoot, rootPrefix, pattern, shouldAbort);
        var changedIndex = 0;
        if (trace is not null)
        {
            trace.IndexChangedParentCount += changedParentPaths.Length;
            trace.IndexChangedReadTicks += Stopwatch.GetTimestamp() - changedReadStarted;
        }

        var batchRowIds = new List<int>(FetchBatchSize);
        var batchPositions = new Dictionary<int, int>(FetchBatchSize);

        var lastAbortCheck = Environment.TickCount64;

        for (var i = 0; i < snapshot.EntryCount; i++)
        {
            if (shouldAbort is not null && i % AbortCheckInterval == 0 && shouldAbort())
            {
                yield break;
            }

            if (!searchable[snapshot.ParentIds[i]])
            {
                continue;
            }

            if (pattern.IsRegex)
            {
                // これ以上照合しないので、ここまでに見つかった分を返して終える
                if (pattern.IsExhausted)
                {
                    break;
                }

                if (shouldAbort is not null && Environment.TickCount64 - lastAbortCheck >= RegexAbortCheckMilliseconds)
                {
                    if (shouldAbort())
                    {
                        yield break;
                    }

                    lastAbortCheck = Environment.TickCount64;
                }
            }

            var nameStart = snapshot.NameOffsets[i];
            var nameLength = snapshot.NameOffsets[i + 1] - nameStart;
            if (!pattern.MatchesFolded(snapshot.PackedNames.AsSpan(nameStart, nameLength)))
            {
                continue;
            }

            batchPositions[snapshot.RowIds[i]] = i;
            batchRowIds.Add(snapshot.RowIds[i]);

            if (batchRowIds.Count < FetchBatchSize)
            {
                continue;
            }

            foreach (var entry in FetchOrdered(snapshot, batchRowIds, batchPositions, changedEntries, ref changedIndex))
            {
                yield return entry;
            }

            batchRowIds.Clear();
            batchPositions.Clear();
        }

        foreach (var entry in FetchOrdered(snapshot, batchRowIds, batchPositions, changedEntries, ref changedIndex))
        {
            yield return entry;
        }

        // 索引側を出し切ったあとに残った引き直し分（並びの最後に来るもの）
        for (; changedIndex < changedEntries.Count; changedIndex++)
        {
            yield return changedEntries[changedIndex].Entry;
        }
    }

    /// <summary>
    /// 1まとまり分の本体をDBから取り出し、索引の並び（＝表示順）へ戻したうえで、
    /// 引き直し分を並びの正しい位置へ差し込みながら返す。
    /// </summary>
    private List<CachedFileSystemEntry> FetchOrdered(
        Snapshot snapshot,
        List<int> batchRowIds,
        Dictionary<int, int> batchPositions,
        List<(CachedFileSystemEntry Entry, bool IsFolder, string FoldedName)> changedEntries,
        ref int changedIndex)
    {
        var trace = SearchPerfTrace.Current;
        var fetchStarted = Stopwatch.GetTimestamp();
        var fetched = _repository.GetEntriesByIds(
            batchRowIds, id => snapshot.ParentPaths[snapshot.ParentIds[batchPositions[id]]]);
        if (trace is not null)
        {
            trace.IndexFetchCount++;
            trace.IndexFetchTicks += Stopwatch.GetTimestamp() - fetchStarted;
        }

        // DBは指定した順では返さないため、索引上の位置（＝表示順）で並べ直す
        var ordered = new List<(int Position, CachedFileSystemEntry Entry)>(fetched.Count);
        foreach (var (id, entry) in fetched)
        {
            if (batchPositions.TryGetValue(id, out var position))
            {
                ordered.Add((position, entry));
            }
        }

        ordered.Sort(static (left, right) => left.Position.CompareTo(right.Position));

        var result = new List<CachedFileSystemEntry>(ordered.Count);
        foreach (var (position, entry) in ordered)
        {
            // 引き直し分のうち、この行より前に並ぶものを先に出す
            while (changedIndex < changedEntries.Count
                && CompareChangedToIndexEntry(changedEntries[changedIndex], snapshot, position) <= 0)
            {
                result.Add(changedEntries[changedIndex].Entry);
                changedIndex++;
            }

            result.Add(entry);
        }

        return result;
    }

    /// <summary>引き直した1件が、索引上の指定位置の行より前に並ぶか（負なら前）。</summary>
    private static int CompareChangedToIndexEntry(
        (CachedFileSystemEntry Entry, bool IsFolder, string FoldedName) changed, Snapshot snapshot, int position)
    {
        // 表示順はフォルダが先。索引側がファイルで引き直し分がフォルダなら、引き直し分が前になる
        var folderCompare = snapshot.IsFolders[position].CompareTo(changed.IsFolder);
        if (folderCompare != 0)
        {
            return folderCompare;
        }

        var start = snapshot.NameOffsets[position];
        var length = snapshot.NameOffsets[position + 1] - start;
        return changed.FoldedName.AsSpan().SequenceCompareTo(snapshot.PackedNames.AsSpan(start, length));
    }

    /// <summary>索引を作ったあとに変わった親フォルダぶんを引き直し、索引と同じ並びに揃える。</summary>
    private List<(CachedFileSystemEntry Entry, bool IsFolder, string FoldedName)> ReadChangedParents(
        string[] changedParentPaths, string normalizedRoot, string rootPrefix, NameSearchPattern pattern, Func<bool>? shouldAbort)
    {
        var entries = new List<(CachedFileSystemEntry Entry, bool IsFolder, string FoldedName)>();

        var targetParentPaths = changedParentPaths
            .Where(changedParentPath => IsUnderRoot(changedParentPath, normalizedRoot, rootPrefix))
            .ToList();

        foreach (var entry in _repository.GetSearchEntriesInParents(targetParentPaths, pattern, shouldAbort))
        {
            entries.Add((entry, entry.IsFolder, NameSearchMatcher.FoldAscii(entry.Name)));
        }

        entries.Sort(static (left, right) =>
        {
            var folderCompare = right.IsFolder.CompareTo(left.IsFolder);
            return folderCompare != 0 ? folderCompare : string.CompareOrdinal(left.FoldedName, right.FoldedName);
        });

        return entries;
    }

    /// <summary>親フォルダのパスが検索の起点そのものか、その配下か。</summary>
    /// <remarks>起点直下のファイルは ParentPath が起点と等しくなるため、前方一致だけでは取りこぼす。</remarks>
    private static bool IsUnderRoot(string parentPath, string normalizedRoot, string rootPrefix)
    {
        return string.Equals(parentPath, normalizedRoot, StringComparison.OrdinalIgnoreCase)
            || parentPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase);
    }

}
