using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using ParallelScope.Utilities;

namespace ParallelScope.Data;

/// <summary>アプリ設定(AppSettings)をJSONファイルとして永続化するリポジトリ。</summary>
public class AppSettingsRepository
{
    private readonly string _settingsPath;

    /// <param name="settingsDirectory">
    /// settings.json を置くフォルダ。null（通常の起動時）ならアプリデータフォルダを使う。
    /// テストから一時フォルダを指定し、実際の設定ファイルを壊さずに動かすための引数。
    /// </param>
    public AppSettingsRepository(string? settingsDirectory = null)
    {
        var appDataDir = settingsDirectory ?? AppDataPathProvider.GetOrCreateAppDataDirectory();
        _settingsPath = Path.Combine(appDataDir, "settings.json");
    }

    // 項目ごとの読み直しで使う。書き出しは既定の名前（プロパティ名そのまま）なので、
    // 大文字小文字だけは緩めて拾う
    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    // ウイルス対策ソフトやバックアップが掴んでいるだけなら、少し待てば読める
    private const int ReadAttemptCount = 5;
    private static readonly TimeSpan ReadRetryDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// 直近の <see cref="Load"/> で、設定ファイルがあるのに読めなかったか（ロック中・権限なし等）。
    /// この間の <see cref="Save"/> は何もしない —— 手元にあるのは既定値なので、書くと読めなかっただけの設定を消してしまう。
    /// </summary>
    public bool LoadFailed { get; private set; }

    /// <summary>設定ファイルを読み込む。存在しない、または読み込みに失敗した場合はデフォルト設定を返す。</summary>
    public AppSettings Load()
    {
        // 書き出しは遅延させているため、読む前に保留分を反映しておく（書いた直後でも最新が読める）
        Flush();
        LoadFailed = false;

        if (!File.Exists(_settingsPath))
        {
            return new AppSettings();
        }

        if (ReadFileWithRetry() is not { } json)
        {
            return new AppSettings();
        }

        try
        {
            return JsonSerializer.Deserialize<AppSettings>(json, ReadOptions) ?? new AppSettings();
        }
        catch (JsonException)
        {
            // 1項目でも型が合わないと丸ごとデフォルトに落ちてしまい、ルートフォルダの設定まで消えたように見える。
            // JSONとして読める限りは項目ごとに拾い直し、壊れている項目だけを捨てる
            return LoadPerProperty(json);
        }
    }

    /// <summary>設定ファイルを読む。読めなければ少し待って繰り返し、それでも駄目なら <see cref="LoadFailed"/> を立てて null を返す。</summary>
    private string? ReadFileWithRetry()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return File.ReadAllText(_settingsPath);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // 存在を確かめた直後に消えた。守る中身は無いので、未作成と同じ扱いにする
                return null;
            }
            catch
            {
                if (attempt >= ReadAttemptCount)
                {
                    LoadFailed = true;
                    return null;
                }
            }

            Thread.Sleep(ReadRetryDelay);
        }
    }

    /// <summary>
    /// 設定を項目ごとに読み直す。読めなかった項目だけを既定値のままにする。
    /// JSON自体が壊れていて読めない場合は、原因を追えるようファイルを退避してから既定値を返す。
    /// </summary>
    private AppSettings LoadPerProperty(string json)
    {
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            root = null;
        }

        var settings = new AppSettings();
        if (root is null)
        {
            BackUpBrokenFile();
            return settings;
        }

        foreach (var property in typeof(AppSettings).GetProperties())
        {
            if (!property.CanWrite)
            {
                continue;
            }

            var node = root.FirstOrDefault(pair =>
                string.Equals(pair.Key, property.Name, StringComparison.OrdinalIgnoreCase)).Value;
            if (node is null)
            {
                continue;
            }

            try
            {
                var value = node.Deserialize(property.PropertyType, ReadOptions);
                if (value is not null)
                {
                    property.SetValue(settings, value);
                }
            }
            catch (JsonException)
            {
                // この項目だけ既定値のままにして、他の設定は残す
            }
        }

        return settings;
    }

    /// <summary>読めなかった settings.json を settings.broken.json へ退避する（上書きで1世代だけ残す）。</summary>
    private void BackUpBrokenFile()
    {
        try
        {
            var brokenPath = Path.Combine(
                Path.GetDirectoryName(_settingsPath)!, "settings.broken.json");
            File.Copy(_settingsPath, brokenPath, true);
        }
        catch
        {
            // 退避できなくても起動は続ける
        }
    }

    /// <summary>
    /// 書き出しをまとめるための待ち時間。フォルダ移動1回で「タブ構成」「アクセス実績」の2回、
    /// タブの開閉ではさらに増えるため、そのたびにUIスレッドから同期I/Oを行わずに済ませる。
    /// </summary>
    private static readonly TimeSpan WriteDelay = TimeSpan.FromMilliseconds(300);

    // 保留中の書き出しは settings.json のパス単位（プロセス全体）で持つ。
    // 同じファイルを指すインスタンスが複数あっても「書いた直後に読める」ことを保証するため
    private static readonly Dictionary<string, AppSettings> PendingWrites =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly object PendingWritesGate = new();
    private static readonly object WriteGate = new();

    /// <summary>
    /// 設定の書き出しを予約する。実際にファイルへ書くのは <see cref="WriteDelay"/> 後で、
    /// その間に来た保存は最後の1件にまとめられる。
    /// 読み出し（<see cref="Load"/>）と終了時（<see cref="Flush"/>）は待たずに反映される。
    /// </summary>
    public void Save(AppSettings settings)
    {
        if (LoadFailed)
        {
            return;
        }

        lock (PendingWritesGate)
        {
            PendingWrites[_settingsPath] = settings;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(WriteDelay).ConfigureAwait(false);
            Flush();
        });
    }

    /// <summary>
    /// 保留中の書き出しがあれば今すぐファイルへ書く（書き込みの途中なら終わるまで待つ）。読み出しの直前と、アプリの終了時に呼ぶ。
    /// 書けなかった場合は黙って諦める（設定ファイルが一時的に書けないだけで操作を失敗させない）。
    /// </summary>
    public void Flush()
    {
        // 取り出しと書き込みを1つのロックの中で行う。取り出しだけ先に済ませると、書き込み中に来た呼び出しが
        // 「保留なし」と見てすぐ戻り、終了時に書き切る前にプロセスが落ちる・読み出しが古い内容を拾う
        lock (WriteGate)
        {
            AppSettings? settings;
            lock (PendingWritesGate)
            {
                if (!PendingWrites.Remove(_settingsPath, out settings))
                {
                    return;
                }
            }

            try
            {
                BeforeWrite?.Invoke();
                WriteToFile(settings);
            }
            catch
            {
                // 書けない状況（ディスクフル・権限など）でも操作は続行させる。
                // 次の保存で改めて書き出されるため、ここでは諦めてよい
            }
        }
    }

    /// <summary>ファイルへ書く直前に呼ぶ（書き込み中の状態をテストで作るためのもの）。</summary>
    internal Action? BeforeWrite { get; set; }

    private void WriteToFile(AppSettings settings)
    {
        var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions
        {
            WriteIndented = true
        });

        // 直接上書きすると、書いている途中の強制終了・電源断で中身が途中で切れ、次の起動で
        // 読めずにルートフォルダ等の設定がすべて既定値へ戻ってしまう。一時ファイルへ書き切って
        // ディスクまで落としてから置き換える（同じフォルダ内の置き換えは途中の状態を残さない）
        var temporaryPath = _settingsPath + ".tmp";
        using (var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(json);
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporaryPath, _settingsPath, overwrite: true);
    }
}
