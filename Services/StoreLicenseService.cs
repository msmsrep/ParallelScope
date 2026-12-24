using System.Security.Cryptography;
using System.Text;
using Windows.Services.Store;

namespace ParallelScope.Services;

/// <summary>
/// Microsoft Storeのアドオン「ParallelScope Plus」（月額サブスクリプションと買い切り）の
/// ライセンス確認・購入を担当する。解放される機能はどちらも同じ。
/// 非パッケージ実行（開発時F5）やStore外配布ではStoreContextが使えないため、その場合は未購入扱いにフォールバックする。
/// </summary>
public sealed class StoreLicenseService
{
    // Partner Centerのサブスクリプションアドオン「PremiumSubscription」のStore ID
    public const string PlusSubscriptionAddOnStoreId = "9PPKXZMGHKKR";

    // Partner Centerの永続（買い切り）アドオンのStore ID
    public const string PlusLifetimeAddOnStoreId = "9N7W86WFP62F";

    // 開発者専用: settings.jsonのDeveloperUnlockKeyのSHA-256がこの値に一致する場合、
    // Storeの購入状態に関わらずPlusを有効にする。ソースコードは公開されているため、
    // キー本体は埋め込まずハッシュのみを保持する（キーを知っているのは開発者だけ）
    private const string DeveloperUnlockKeyHashHex = "7C629C2677F717CC31D3E8F2C9937795FDEDB8515E433309962632E98112DB7E";

    private StoreContext? _context;
    private bool _isDeveloperUnlocked;
    private Task<LicenseQueryResult>? _prefetchedLicense;

    /// <summary>Plus機能が現在有効か（月額・買い切りのどちらか）。RefreshLicenseAsync完了までは false か、ApplyProvisionalState で入れた仮の値。</summary>
    public bool IsPlusActive { get; private set; }

    /// <summary>月額サブスクリプションが現在有効か。</summary>
    public bool IsSubscriptionActive { get; private set; }

    /// <summary>買い切り版を購入済みか。</summary>
    public bool IsLifetimeOwned { get; private set; }

    /// <summary>StoreContextが利用可能か（パッケージ実行かつStore APIの初期化に成功したか）。</summary>
    public bool IsStoreAvailable => _context is not null;

    /// <summary>
    /// settings.jsonの開発者キーを検証し、正しければPlusを強制的に有効化する。RefreshLicenseAsyncより先に呼ぶ。
    /// </summary>
    public void ApplyDeveloperUnlockKey(string? key)
    {
        _isDeveloperUnlocked = !string.IsNullOrEmpty(key)
            && Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))
                .Equals(DeveloperUnlockKeyHashHex, StringComparison.OrdinalIgnoreCase);

        if (_isDeveloperUnlocked)
        {
            IsPlusActive = true;
        }
    }

    /// <summary>
    /// Storeのライセンス情報を取得してIsPlusActiveを更新する。起動時と設定画面表示時に呼ぶ。
    /// ライセンスはStoreがローカルにキャッシュしているためオフラインでも判定できる。
    /// </summary>
    public async Task RefreshLicenseAsync()
    {
        if (_isDeveloperUnlocked)
        {
            IsPlusActive = true;
            return;
        }

#if DEBUG
        // 開発時（非パッケージ実行）はStoreライセンスを取得できないため、
        // 購入済みUIの動作確認用に環境変数で強制的に有効化できるようにする
        if (Environment.GetEnvironmentVariable("PARALLELSCOPE_DEBUG_PLUS") == "1")
        {
            IsPlusActive = true;
            return;
        }
#endif
        // 起動直後に裏で始めた問い合わせがあれば、その結果を受け取る（1回だけ）
        var prefetched = Interlocked.Exchange(ref _prefetchedLicense, null);
        ApplyQueryResult(await (prefetched ?? QueryStoreLicenseAsync(_context)));
    }

    /// <summary>
    /// 問い合わせの結果を反映する。確かめられなかった場合（Store側の一時的なエラー）は、いまの状態
    /// （前回の起動で確定した仮の値）を保つ —— 未購入と見なすと、購読中でもPlus機能が使えなくなるため。
    /// </summary>
    internal void ApplyQueryResult(LicenseQueryResult result)
    {
        _context = result.Context ?? _context;
        if (!result.IsConfirmed)
        {
            return;
        }

        IsSubscriptionActive = result.IsSubscriptionActive;
        IsLifetimeOwned = result.IsLifetimeOwned;
        IsPlusActive = IsSubscriptionActive || IsLifetimeOwned;
    }

    /// <summary>
    /// 購読状態が確定するまでの仮の値を入れる（前回の起動で確定した状態）。起動直後、<see cref="RefreshLicenseAsync"/> より前に呼ぶ。
    /// Storeへの問い合わせを待たずに画面を組み立てるためのもので、確定すれば上書きされる。
    /// 月額・買い切りの別は確定するまで分からないため、<see cref="IsPlusActive"/> だけを立てる。
    /// </summary>
    public void ApplyProvisionalState(bool isPlusActive)
    {
        IsPlusActive = isPlusActive;
    }

    /// <summary>
    /// Storeへの問い合わせを裏で始めておく。起動直後に1回だけ呼ぶ。
    /// パッケージ実行ではStoreContextの初期化だけで呼び出し元のスレッドが数百ms止まり、
    /// UIスレッドで行うとそのぶんウィンドウの初回描画が遅れるため。
    /// 結果は次の <see cref="RefreshLicenseAsync"/> で受け取るまでプロパティへは反映しない
    /// （画面側は確定前の値（仮の値）で組み立てて確定時にまとめて直すため、UIスレッドの外で途中に値が変わらないようにする）。
    /// </summary>
    public void StartPrefetch()
    {
        _prefetchedLicense = Task.Run(() => QueryStoreLicenseAsync(null));
    }

    private static async Task<LicenseQueryResult> QueryStoreLicenseAsync(StoreContext? context)
    {
        // package identityが無い（非パッケージ実行）ならStoreから買えないため、未購入で確定する
        if (!HasPackageIdentity())
        {
            return new LicenseQueryResult(null, IsConfirmed: true, false, false);
        }

        try
        {
            context ??= StoreContext.GetDefault();
            var license = await context.GetAppLicenseAsync();
            // アドオンライセンスはSkuStoreIdが「StoreId/xxxx」形式になるため前方一致で判定する。
            // サブスクリプションの期限切れ・解約済みはIsActiveがfalseになる（買い切りは返金時のみfalse）
            return new LicenseQueryResult(
                context,
                IsConfirmed: true,
                HasActiveLicense(license, PlusSubscriptionAddOnStoreId),
                HasActiveLicense(license, PlusLifetimeAddOnStoreId));
        }
        catch
        {
            return new LicenseQueryResult(context, IsConfirmed: false, false, false);
        }
    }

    private static bool HasPackageIdentity()
    {
        try
        {
            return Windows.ApplicationModel.Package.Current is not null;
        }
        catch
        {
            // 非パッケージ実行ではプロパティの取得自体が例外になる
            return false;
        }
    }

    /// <param name="IsConfirmed">購入状態を確かめられたか。falseなら残りの値に意味は無い。</param>
    internal readonly record struct LicenseQueryResult(
        StoreContext? Context,
        bool IsConfirmed,
        bool IsSubscriptionActive,
        bool IsLifetimeOwned);

    private static bool HasActiveLicense(StoreAppLicense license, string addOnStoreId)
        => license.AddOnLicenses.Values
            .Any(x => x.IsActive && x.SkuStoreId.StartsWith(addOnStoreId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Plusアドオンのストア表示価格（例: "¥300"）をStore IDごとに取得する。取得できない場合は空。
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> GetPlusFormattedPricesAsync()
    {
        if (_context is null)
        {
            return new Dictionary<string, string>();
        }

        try
        {
            // サブスクリプションアドオン・永続アドオンのどちらもProductKindは"Durable"として返されるため1回で取れる
            var result = await _context.GetStoreProductsAsync(
                new[] { "Durable" },
                new[] { PlusSubscriptionAddOnStoreId, PlusLifetimeAddOnStoreId });

            var prices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var product in result.Products.Values)
            {
                var price = product.Price?.FormattedPrice;
                if (!string.IsNullOrEmpty(product.StoreId) && !string.IsNullOrEmpty(price))
                {
                    prices[product.StoreId] = price;
                }
            }

            return prices;
        }
        catch
        {
            return new Dictionary<string, string>();
        }
    }

    /// <summary>
    /// 購入ダイアログを表示してPlusアドオン（月額または買い切り）の購入を試みる。UIスレッドから呼ぶこと。
    /// 成功（または購入済み）ならライセンス状態を更新してtrueを返す。
    /// </summary>
    public async Task<bool> PurchasePlusAsync(IntPtr hwnd, string addOnStoreId)
    {
        if (_context is null)
        {
            return false;
        }

        try
        {
            // デスクトップアプリでは購入ダイアログを表示する前にウィンドウとの関連付けが必須
            WinRT.Interop.InitializeWithWindow.Initialize(_context, hwnd);
            var result = await _context.RequestPurchaseAsync(addOnStoreId);
            if (result.Status is StorePurchaseStatus.Succeeded or StorePurchaseStatus.AlreadyPurchased)
            {
                if (addOnStoreId.Equals(PlusLifetimeAddOnStoreId, StringComparison.OrdinalIgnoreCase))
                {
                    IsLifetimeOwned = true;
                }
                else
                {
                    IsSubscriptionActive = true;
                }

                IsPlusActive = true;
            }

            return IsPlusActive;
        }
        catch
        {
            return false;
        }
    }
}
