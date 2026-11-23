using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace RakutenTravelMcp;

/// <summary>
/// 楽天トラベルの地区コードの 1 区分。Large/Middle/Small/Detail のうち、自分より上の区分と自分の区分が入る。
/// HasChildren が true の区分は、空室検索では子の区分まで指定しないといけない。
/// </summary>
public sealed record Area(
    string LargeCode, string LargeName,
    string? MiddleCode, string? MiddleName,
    string? SmallCode, string? SmallName,
    string? DetailCode, string? DetailName)
{
    public bool HasChildren { get; set; }

    public string Level => DetailCode is not null ? "detail" : SmallCode is not null ? "small" : MiddleCode is not null ? "middle" : "large";

    /// <summary>「福岡 > 福岡市 > 博多・祇園・中洲」のような表示名（大区分の「日本」は省く）。</summary>
    public string Path => string.Join(" > ", new[] { LargeCode == "japan" ? null : LargeName, MiddleName, SmallName, DetailName }.Where(x => x is not null));

    /// <summary>空室検索の area にそのまま渡せる「middle/small/detail」形式のコード。</summary>
    public string Code => string.Join("/", new[] { MiddleCode, SmallCode, DetailCode }.Where(x => x is not null));

    public string Key => $"{LargeCode}/{Code}";
}

/// <summary>
/// 楽天ウェブサービスの楽天トラベル系 API（openapi.rakuten.co.jp）を呼ぶクライアント。
/// アプリ ID と Access Key は環境変数で受け取り、コードには持たない。
/// </summary>
public sealed class RakutenClient(IHttpClientFactory httpClientFactory, ILogger<RakutenClient> logger)
{
    public const string HttpClientName = "rakuten";

    // テストでモックサーバーに向けられるよう、接続先も環境変数で変えられるようにしておく
    private static readonly string BaseUrl = Env("RAKUTEN_BASE_URL", "https://openapi.rakuten.co.jp/engine/api/Travel").TrimEnd('/');
    private static readonly string? AppId = Env("RAKUTEN_APP_ID");
    private static readonly string? AccessKey = Env("RAKUTEN_ACCESS_KEY");
    private static readonly string? AffiliateId = Env("RAKUTEN_AFFILIATE_ID");
    // アプリ種別が「Web アプリケーション」のときは、許可 Web サイトに登録したドメインを Referer / Origin で送る必要がある
    private static readonly string? Referer = Env("RAKUTEN_REFERER");

    // 新 API は連続で呼ぶとすぐ 429 になるので、全体で 1 本ずつ、間を空けて呼ぶ
    private static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(1200);
    private readonly SemaphoreSlim _gate = new(1);
    private DateTimeOffset _lastCall = DateTimeOffset.MinValue;

    // 地区コードはめったに変わらないので 1 日覚えておく。空室は変わるので 5 分だけ
    private static readonly TimeSpan AreaTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan SearchTtl = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, Task<object> Value)> _cache = new();

    public static bool HasAffiliateId => AffiliateId is not null;

    /// <summary>全国の地区コード（大・中・小・細区分をすべて平らにしたもの）。</summary>
    public Task<IReadOnlyList<Area>> AreasAsync(CancellationToken ct) =>
        CachedAsync<IReadOnlyList<Area>>("areas", AreaTtl, ct, async () =>
        {
            using var doc = await GetAsync("GetAreaClass/20131024", [], CancellationToken.None)
                ?? throw new McpException("楽天トラベルの地区コードを取得できませんでした。");
            var areas = ParseAreas(doc.RootElement);
            logger.LogInformation("楽天トラベルの地区コードを読み込みました（{Count} 区分）", areas.Count);
            return areas;
        });

    /// <summary>空室検索（VacantHotelSearch）。該当なしのときは null。</summary>
    public Task<JsonElement?> VacantHotelSearchAsync(IReadOnlyList<KeyValuePair<string, string>> query, CancellationToken ct) =>
        SearchCachedAsync("VacantHotelSearch/20170426", query, ct);

    /// <summary>キーワード検索（KeywordHotelSearch）。該当なしのときは null。</summary>
    public Task<JsonElement?> KeywordHotelSearchAsync(IReadOnlyList<KeyValuePair<string, string>> query, CancellationToken ct) =>
        SearchCachedAsync("KeywordHotelSearch/20170426", query, ct);

    private Task<JsonElement?> SearchCachedAsync(string api, IReadOnlyList<KeyValuePair<string, string>> query, CancellationToken ct)
    {
        var key = api + "?" + string.Join("&", query.Select(p => $"{p.Key}={p.Value}"));
        return CachedAsync<JsonElement?>(key, SearchTtl, ct, async () =>
        {
            using var doc = await GetAsync(api, query, CancellationToken.None);
            return doc?.RootElement.Clone();
        });
    }

    /// <summary>API を 1 回呼ぶ。404（該当なし）は null。それ以外の失敗は McpException。</summary>
    private async Task<JsonDocument?> GetAsync(string api, IReadOnlyList<KeyValuePair<string, string>> query, CancellationToken ct)
    {
        if (AppId is null || AccessKey is null)
            throw new McpException(
                "楽天ウェブサービスのアプリ ID と Access Key が設定されていません。" +
                "環境変数 RAKUTEN_APP_ID と RAKUTEN_ACCESS_KEY を設定して MCP サーバーを起動し直してください（登録手順は README）。");

        var url = new StringBuilder($"{BaseUrl}/{api}?format=json&applicationId={Uri.EscapeDataString(AppId)}");
        if (AffiliateId is not null) url.Append("&affiliateId=").Append(Uri.EscapeDataString(AffiliateId));
        foreach (var (k, v) in query) url.Append('&').Append(k).Append('=').Append(Uri.EscapeDataString(v));

        var http = httpClientFactory.CreateClient(HttpClientName);
        for (var attempt = 0; ; attempt++)
        {
            HttpStatusCode status;
            string body;
            await _gate.WaitAsync(ct);
            try
            {
                var wait = _lastCall + MinInterval - DateTimeOffset.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);

                using var req = new HttpRequestMessage(HttpMethod.Get, url.ToString());
                // Access Key はクエリにも書けるが、URL がログに残らないようヘッダーで送る
                req.Headers.TryAddWithoutValidation("accessKey", AccessKey);
                if (Referer is not null)
                {
                    req.Headers.TryAddWithoutValidation("Referer", Referer);
                    req.Headers.TryAddWithoutValidation("Origin", new Uri(Referer).GetLeftPart(UriPartial.Authority));
                }
                using var res = await http.SendAsync(req, ct);
                status = res.StatusCode;
                body = await res.Content.ReadAsStringAsync(ct);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                throw new McpException($"楽天ウェブサービスに接続できませんでした: {e.Message}");
            }
            finally
            {
                _lastCall = DateTimeOffset.UtcNow;
                _gate.Release();
            }

            if (status == HttpStatusCode.OK) return JsonDocument.Parse(body);
            if (status == HttpStatusCode.NotFound && body.Contains("not_found", StringComparison.Ordinal)) return null;
            if (status == HttpStatusCode.TooManyRequests && attempt < 2)
            {
                logger.LogInformation("楽天ウェブサービスが混んでいるので待ってから再試行します（{Api}）", api);
                await Task.Delay(TimeSpan.FromSeconds(2 + attempt * 2), ct);
                continue;
            }

            var message = ErrorMessage(body);
            logger.LogWarning("楽天ウェブサービスがエラーを返しました（{Api}: HTTP {Status} {Message}）", api, (int)status, message);
            throw new McpException(((int)status) switch
            {
                400 => $"楽天ウェブサービスが条件の誤りを返しました: {message}",
                401 or 403 =>
                    $"楽天ウェブサービスに認証を断られました（HTTP {(int)status}: {message}）。" +
                    "RAKUTEN_APP_ID と RAKUTEN_ACCESS_KEY が同じアプリのものか、Access Key を省略されずに全文コピーしたかを確かめてください。" +
                    "アプリ種別がバックエンドサービスなら今の IP アドレスが許可 IP に入っているか、Web アプリケーションなら RAKUTEN_REFERER が許可 Web サイトと合っているかも確かめてください。",
                429 => "楽天ウェブサービスへのリクエストが多すぎると断られました。少し待ってから試してください。",
                503 when message.Contains("maintenance", StringComparison.OrdinalIgnoreCase) => $"楽天ウェブサービスはメンテナンス中です: {message}",
                _ => $"楽天ウェブサービスがエラーを返しました（HTTP {(int)status}）: {message}",
            });
        }
    }

    /// <summary>エラー応答の本文から説明を取り出す。形式が 2 通りある（error/error_description と errors.errorMessage）。</summary>
    private static string ErrorMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var r = doc.RootElement;
            if (r.ValueKind == JsonValueKind.Object)
            {
                if (r.TryGetProperty("error_description", out var d) && d.ValueKind == JsonValueKind.String) return d.GetString()!;
                if (r.TryGetProperty("errors", out var es) && es.ValueKind == JsonValueKind.Object
                    && es.TryGetProperty("errorMessage", out var em) && em.ValueKind == JsonValueKind.String) return em.GetString()!;
                if (r.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) return m.GetString()!;
            }
        }
        catch (JsonException) { }
        return body.Length > 200 ? body[..200] : body;
    }

    /// <summary>
    /// 地区コード API の応答を平らにする。formatVersion=1 では区分コードの入ったオブジェクトと子の区分の配列が
    /// 同じ配列に並ぶので、文書の順にたどりながら、いま見ている大・中・小区分を覚えておく。
    /// </summary>
    internal static List<Area> ParseAreas(JsonElement root)
    {
        var list = new List<Area>();
        var byKey = new Dictionary<string, Area>();
        string?[] code = new string?[4], name = new string?[4];
        string[] levels = ["large", "middle", "small", "detail"];

        void Walk(JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Array:
                    foreach (var x in e.EnumerateArray()) Walk(x);
                    break;
                case JsonValueKind.Object:
                    for (var i = 0; i < 4; i++)
                    {
                        if (!e.TryGetProperty($"{levels[i]}ClassCode", out var c) || c.ValueKind != JsonValueKind.String) continue;
                        code[i] = c.GetString();
                        name[i] = e.TryGetProperty($"{levels[i]}ClassName", out var n) ? n.GetString() : code[i];
                        for (var j = i + 1; j < 4; j++) code[j] = name[j] = null;
                        var a = new Area(code[0] ?? "japan", name[0] ?? "日本", code[1], name[1], code[2], name[2], code[3], name[3]);
                        if (byKey.TryAdd(a.Key, a)) list.Add(a);
                        // 親に子があると印を付ける
                        var parent = i switch
                        {
                            1 => $"{a.LargeCode}/",
                            2 => $"{a.LargeCode}/{a.MiddleCode}",
                            3 => $"{a.LargeCode}/{a.MiddleCode}/{a.SmallCode}",
                            _ => null,
                        };
                        if (parent is not null && byKey.TryGetValue(parent, out var p)) p.HasChildren = true;
                        break;
                    }
                    foreach (var p in e.EnumerateObject())
                        if (p.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object) Walk(p.Value);
                    break;
            }
        }

        Walk(root);
        return list;
    }

    private async Task<T> CachedAsync<T>(string key, TimeSpan ttl, CancellationToken ct, Func<Task<T>> load)
    {
        var now = DateTimeOffset.UtcNow;
        var entry = _cache.AddOrUpdate(key,
            _ => (now + ttl, Box(load)),
            (_, old) => old.Expires > now && !old.Value.IsFaulted ? old : (now + ttl, Box(load)));
        return (T)(await entry.Value.WaitAsync(ct))!;

        static async Task<object> Box(Func<Task<T>> f) => (await f())!;
    }

    private static string? Env(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v.Trim() : null;

    private static string Env(string name, string fallback) => Env(name) ?? fallback;
}
