using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace RakutenTravelMcp;

/// <summary>楽天トラベルの宿を探し、空室と料金を返すツール。予約はしない（予約ページへのリンクまで）。</summary>
[McpServerToolType]
public sealed class RakutenTravelTools(RakutenClient client)
{
    private static readonly TimeZoneInfo Jst = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");

    // ---- search_areas ----

    [McpServerTool(Name = "search_areas", ReadOnly = true, Idempotent = true)]
    [Description("""
        楽天トラベルの地区（都道府県 > 市・地域 > 駅周辺などの細かい地区）を名前で探す。
        返した code は search_vacant_hotels の area にそのまま使える。search_vacant_hotels の area には地名をそのまま書いてもよいので、
        地名がどの地区に当たるか分からないとき・候補が多くて絞れないときに使う。
        searchable が false の地区は下にさらに細かい地区があり、そのままでは空室検索に使えない（children を見て選ぶ）。
        """)]
    public async Task<object> SearchAreas(
        [Description("地区名の一部（例: 博多、札幌、那覇、福岡）。空白区切りで複数書くとすべてを含む地区")] string query,
        [Description("返す件数 (1〜50)。既定 20")] int limit = 20,
        CancellationToken ct = default)
    {
        var areas = await client.AreasAsync(ct);
        var hits = MatchAreas(areas, query);
        limit = Math.Clamp(limit, 1, 50);
        return new
        {
            total = hits.Count,
            areas = hits.Take(limit).Select(a => AreaView(a, areas)).ToList(),
            note = hits.Count == 0 ? "見つかりませんでした。都道府県名や市の名前など、短い地名で試してください。" : null,
        };
    }

    // ---- search_hotels ----

    [McpServerTool(Name = "search_hotels", ReadOnly = true, Idempotent = true)]
    [Description("""
        楽天トラベルの宿をキーワード（施設名・地名・ホテルチェーン名など）で探す。空室や日付ごとの料金は分からない（最安料金の目安だけ）。
        返した hotel_no を search_vacant_hotels の hotel_nos に渡すと、その宿の空室と料金を調べられる。
        「博多のアパホテル」「東横イン 札幌」のように、泊まりたい宿やチェーンが決まっているときに使う。
        """)]
    public async Task<object> SearchHotels(
        [Description("キーワード（2 文字以上。例: アパホテル 博多、ドーミーイン 札幌、那覇 国際通り）。空白区切りで AND")] string keyword,
        [Description("都道府県に当たる楽天の中区分コードか都道府県名（例: fukuoka、福岡）で絞る。省略時は全国")] string? prefecture = null,
        [Description("並び順。standard（おすすめ順、既定）, cheap（最安料金が安い順）, expensive（高い順）")] string sort = "standard",
        [Description("返す件数 (1〜30)。既定 10")] int limit = 10,
        [Description("ページ (1〜100)。既定 1")] int page = 1,
        CancellationToken ct = default)
    {
        if (keyword.Trim().Length < 2) throw new McpException("keyword は 2 文字以上で指定してください。");
        var q = new List<KeyValuePair<string, string>>
        {
            new("keyword", keyword.Trim()),
            new("hits", Math.Clamp(limit, 1, 30).ToString(CultureInfo.InvariantCulture)),
            new("page", Math.Clamp(page, 1, 100).ToString(CultureInfo.InvariantCulture)),
            new("responseType", "large"),
            new("datumType", "1"),
            new("sort", SortValue(sort)),
        };
        if (!string.IsNullOrWhiteSpace(prefecture))
            q.Add(new("middleClassCode", await ResolvePrefectureAsync(prefecture, ct)));

        var root = await client.KeywordHotelSearchAsync(q, ct);
        if (root is null) return new { total = 0, hotels = Array.Empty<object>(), note = "見つかりませんでした。キーワードを短くする・別の呼び方にするなどで試してください。" };

        var hotels = ParseHotels(root.Value).Select(h => HotelView(h.Basic, h.Detail, null, null)).ToList();
        var paging = Paging(root.Value);
        return new
        {
            total = paging.RecordCount,
            page = paging.Page,
            page_count = paging.PageCount,
            hotels,
        };
    }

    // ---- search_vacant_hotels ----

    [McpServerTool(Name = "search_vacant_hotels", ReadOnly = true, Idempotent = true)]
    [Description("""
        楽天トラベルで、泊まる日・人数・場所を指定して、予約できる空室のある宿と、その料金（宿泊プランごと）を探す。予約はしない（予約ページの URL を返す）。
        場所は次のどれか 1 つで指定する: area（地名か search_areas の code。例: 博多、札幌 すすきの、fukuoka/fukuoka/hakata）、
        latitude と longitude（世界測地系の度。半径 radius_km 以内）、hotel_nos（search_hotels の hotel_no。最大 15 軒）。
        既定では 1 泊目の料金が安い順に並べ、宿ごとに条件に合うプランを最大 3 件返す。料金は税・サービス料込み。
        「12/10〜13 に博多で 1 人 1 泊 1 万円以下の宿」のようなときに使う。
        """)]
    public async Task<object> SearchVacantHotels(
        [Description("チェックイン日 YYYY-MM-DD")] string checkin,
        [Description("チェックアウト日 YYYY-MM-DD。省略時は nights から")] string? checkout = null,
        [Description("泊数。checkout を省略したときに使う。既定 1")] int nights = 1,
        [Description("地名（例: 博多、天神、札幌駅、那覇）か search_areas の code（例: fukuoka/fukuoka/hakata）")] string? area = null,
        [Description("緯度（世界測地系・度。例: 33.5902）。longitude と一緒に指定")] double? latitude = null,
        [Description("経度（世界測地系・度。例: 130.4207）")] double? longitude = null,
        [Description("緯度経度で探すときの半径 km (0.1〜3.0)。既定 1")] double radius_km = 1,
        [Description("楽天の施設番号（search_hotels の hotel_no）。最大 15 軒")] int[]? hotel_nos = null,
        [Description("大人の人数 (1〜10)。既定 1")] int adults = 1,
        [Description("部屋数 (1〜10)。既定 1")] int rooms = 1,
        [Description("1 泊目の料金の上限（円）。料金が 1 人あたりのプランは 1 人あたり、1 室あたりのプランは 1 室あたりで比べられる")] int? max_charge = null,
        [Description("1 泊目の料金の下限（円）")] int? min_charge = null,
        [Description("絞り込み（複数可）: 禁煙, 朝食, 夕食, 大浴場, 温泉, インターネット（英語の kinen, breakfast, dinner, daiyoku, onsen, internet も可）")] string[]? conditions = null,
        [Description("並び順。cheap（料金が安い順、既定）, standard（おすすめ順）, expensive（高い順）")] string sort = "cheap",
        [Description("返す宿の数 (1〜30)。既定 10")] int limit = 10,
        [Description("ページ (1〜100)。既定 1")] int page = 1,
        CancellationToken ct = default)
    {
        var (inDate, outDate) = ParseStay(checkin, checkout, nights);
        var stayNights = outDate.DayNumber - inDate.DayNumber;

        var q = new List<KeyValuePair<string, string>>
        {
            new("checkinDate", inDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            new("checkoutDate", outDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            new("adultNum", Math.Clamp(adults, 1, 10).ToString(CultureInfo.InvariantCulture)),
            new("roomNum", Math.Clamp(rooms, 1, 10).ToString(CultureInfo.InvariantCulture)),
            new("hits", Math.Clamp(limit, 1, 30).ToString(CultureInfo.InvariantCulture)),
            new("page", Math.Clamp(page, 1, 100).ToString(CultureInfo.InvariantCulture)),
            new("searchPattern", "0"),
            new("responseType", "large"),
            new("datumType", "1"),
            new("sort", SortValue(sort)),
        };

        Area? resolvedArea = null;
        var hotelNos = (hotel_nos ?? []).Where(n => n > 0).Distinct().ToList();
        if (hotelNos.Count > 0)
        {
            if (hotelNos.Count > 15) throw new McpException("hotel_nos は 15 軒までです。");
            q.Add(new("hotelNo", string.Join(",", hotelNos)));
        }
        else if (latitude is not null || longitude is not null)
        {
            if (latitude is null || longitude is null) throw new McpException("latitude と longitude は両方指定してください。");
            q.Add(new("latitude", latitude.Value.ToString("0.0######", CultureInfo.InvariantCulture)));
            q.Add(new("longitude", longitude.Value.ToString("0.0######", CultureInfo.InvariantCulture)));
            q.Add(new("searchRadius", Math.Round(Math.Clamp(radius_km, 0.1, 3.0), 1).ToString("0.0", CultureInfo.InvariantCulture)));
        }
        else if (!string.IsNullOrWhiteSpace(area))
        {
            resolvedArea = await ResolveAreaAsync(area, ct);
            q.Add(new("largeClassCode", resolvedArea.LargeCode));
            if (resolvedArea.MiddleCode is not null) q.Add(new("middleClassCode", resolvedArea.MiddleCode));
            if (resolvedArea.SmallCode is not null) q.Add(new("smallClassCode", resolvedArea.SmallCode));
            if (resolvedArea.DetailCode is not null) q.Add(new("detailClassCode", resolvedArea.DetailCode));
        }
        else
        {
            throw new McpException("場所を area・latitude と longitude・hotel_nos のどれかで指定してください。");
        }

        if (max_charge is not null) q.Add(new("maxCharge", Math.Max(0, max_charge.Value).ToString(CultureInfo.InvariantCulture)));
        if (min_charge is not null) q.Add(new("minCharge", Math.Max(0, min_charge.Value).ToString(CultureInfo.InvariantCulture)));
        if (max_charge is not null && min_charge is not null && max_charge <= min_charge)
            throw new McpException("max_charge は min_charge より大きくしてください。");
        var squeeze = (conditions ?? []).Select(SqueezeValue).Where(x => x is not null).Distinct().ToList();
        if (squeeze.Count > 0) q.Add(new("squeezeCondition", string.Join(",", squeeze)));

        var root = await client.VacantHotelSearchAsync(q, ct);
        var condition = new
        {
            checkin = inDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            checkout = outDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            nights = stayNights,
            adults = Math.Clamp(adults, 1, 10),
            rooms = Math.Clamp(rooms, 1, 10),
            area = resolvedArea is null ? null : new { resolvedArea.Path, resolvedArea.Code },
        };
        if (root is null)
            return new
            {
                condition,
                total = 0,
                hotels = Array.Empty<object>(),
                note = "条件に合う空室はありませんでした。日付・料金の上限・絞り込みを緩める、地区を広げる（search_areas で上の地区）などで試してください。",
            };

        var paging = Paging(root.Value);
        var hotels = ParseHotels(root.Value)
            .Select(h => HotelView(h.Basic, h.Detail, h.Rooms, (stayNights, Math.Clamp(adults, 1, 10), Math.Clamp(rooms, 1, 10))))
            .ToList();
        return new
        {
            condition,
            total = paging.RecordCount,
            page = paging.Page,
            page_count = paging.PageCount,
            hotels,
            price_note = stayNights > 1
                ? "楽天の空室検索 API が返す料金は 1 泊目の分だけ。stay_total_estimate は 1 泊目の料金×泊数の目安で、曜日によって変わる。正しい合計は reserve_url の予約ページで確かめる。"
                : "料金は税・サービス料込み。正しい金額は reserve_url の予約ページで確かめる。",
        };
    }

    // ---- 地区の解決 ----

    private async Task<Area> ResolveAreaAsync(string input, CancellationToken ct)
    {
        var areas = await client.AreasAsync(ct);
        var s = input.Trim();

        // コード指定（middle/small/detail、先頭に japan/ が付いていてもよい）
        if (s.Contains('/') && s.All(c => c is '/' or '-' or '_' || char.IsAsciiLetterOrDigit(c)))
        {
            var code = s.StartsWith("japan/", StringComparison.OrdinalIgnoreCase) ? s[6..] : s;
            var byCode = areas.FirstOrDefault(a => a.LargeCode == "japan" && string.Equals(a.Code, code, StringComparison.OrdinalIgnoreCase))
                ?? throw new McpException($"地区コード「{input}」が見つかりません。search_areas で探してください。");
            return byCode.HasChildren ? throw NeedChild(byCode, areas) : byCode;
        }

        var hits = MatchAreas(areas, s);
        if (hits.Count == 0) throw new McpException($"「{input}」に当たる楽天トラベルの地区が見つかりません。search_areas で地名を短くして探すか、latitude / longitude で指定してください。");

        var leaves = hits.Where(a => !a.HasChildren).ToList();
        // 名前がちょうど一致するものを優先
        var exact = leaves.Where(a => LastName(a) == Normalize(s)).ToList();
        if (exact.Count == 1) return exact[0];
        if (leaves.Count == 1) return leaves[0];
        if (leaves.Count == 0 && hits.Count == 1) throw NeedChild(hits[0], areas);
        // 小区分で一致し、その下の細区分が 1 つだけ当たるときなどもここで迷う。候補を返して選んでもらう
        var cands = (leaves.Count > 0 ? leaves : hits).Take(15).Select(a => $"{a.Path}（{a.Code}）");
        throw new McpException($"「{input}」に当たる地区が複数あります。area に code を指定してください: {string.Join("、", cands)}");
    }

    private async Task<string> ResolvePrefectureAsync(string input, CancellationToken ct)
    {
        var areas = await client.AreasAsync(ct);
        var s = Normalize(input).TrimEnd('都', '府', '県');
        var pref = areas.FirstOrDefault(a => a.Level == "middle" && a.LargeCode == "japan"
                       && (string.Equals(a.MiddleCode, input.Trim(), StringComparison.OrdinalIgnoreCase) || Normalize(a.MiddleName!).TrimEnd('都', '府', '県') == s))
                   ?? throw new McpException($"「{input}」に当たる都道府県が見つかりません（例: 福岡、hokkaido）。");
        return pref.MiddleCode!;
    }

    private static McpException NeedChild(Area a, IReadOnlyList<Area> areas) =>
        new($"「{a.Path}」は広すぎるので、下の地区を area に指定してください: " +
            string.Join("、", Children(a, areas).Take(30).Select(c => $"{LastNameRaw(c)}（{c.Code}）")));

    private static List<Area> MatchAreas(IReadOnlyList<Area> areas, string query)
    {
        var tokens = Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (tokens.Count == 0) return [];
        return areas
            .Where(a => a.LargeCode == "japan" && a.Level != "large")
            .Where(a => tokens.All(t => Normalize(a.Path).Contains(t, StringComparison.Ordinal)
                                     || a.Code.Contains(t, StringComparison.OrdinalIgnoreCase)))
            // 自分の名前に当たるものを先に、その中では細かい地区を先に
            .OrderByDescending(a => tokens.Any(t => LastName(a).Contains(t, StringComparison.Ordinal)))
            .ThenByDescending(a => a.HasChildren ? 0 : 1)
            .ToList();
    }

    private static IEnumerable<Area> Children(Area a, IReadOnlyList<Area> areas) => areas.Where(c =>
        c.LargeCode == a.LargeCode && a.Level switch
        {
            "middle" => c.Level == "small" && c.MiddleCode == a.MiddleCode,
            "small" => c.Level == "detail" && c.MiddleCode == a.MiddleCode && c.SmallCode == a.SmallCode,
            _ => false,
        });

    private static object AreaView(Area a, IReadOnlyList<Area> areas) => new
    {
        code = a.Code,
        name = a.Path,
        searchable = !a.HasChildren,
        children = a.HasChildren ? Children(a, areas).Select(c => new { code = c.Code, name = LastNameRaw(c), searchable = !c.HasChildren }).ToList() : null,
    };

    private static string LastNameRaw(Area a) => a.DetailName ?? a.SmallName ?? a.MiddleName ?? a.LargeName;
    private static string LastName(Area a) => Normalize(LastNameRaw(a));

    // ---- 応答の読み取り ----

    private sealed record HotelData(JsonElement Basic, JsonElement? Detail, List<(JsonElement Room, JsonElement? Charge)> Rooms);

    /// <summary>
    /// hotels の各要素から hotelBasicInfo などを取り出す。formatVersion=1 では
    /// {"hotel":[{"hotelBasicInfo":{}},{"roomInfo":[{"roomBasicInfo":{}},{"dailyCharge":{}}]},...]} のように
    /// 情報ごとに別のオブジェクトに分かれて並ぶので、名前で探す。
    /// </summary>
    private static List<HotelData> ParseHotels(JsonElement root)
    {
        var list = new List<HotelData>();
        if (!root.TryGetProperty("hotels", out var hotels) || hotels.ValueKind != JsonValueKind.Array) return list;
        foreach (var h in hotels.EnumerateArray())
        {
            if (Find(h, "hotelBasicInfo") is not { } basic) continue;
            var rooms = new List<(JsonElement, JsonElement?)>();
            foreach (var ri in FindAll(h, "roomInfo"))
            {
                if (Find(ri, "roomBasicInfo") is { } rb) rooms.Add((rb, Find(ri, "dailyCharge")));
            }
            list.Add(new HotelData(basic, Find(h, "hotelDetailInfo"), rooms));
        }
        return list;
    }

    private static (int RecordCount, int Page, int PageCount) Paging(JsonElement root) =>
        root.TryGetProperty("pagingInfo", out var p) && p.ValueKind == JsonValueKind.Object
            ? (Int(p, "recordCount") ?? 0, Int(p, "page") ?? 1, Int(p, "pageCount") ?? 1)
            : (0, 1, 1);

    private static object HotelView(JsonElement b, JsonElement? d, List<(JsonElement Room, JsonElement? Charge)>? rooms, (int Nights, int Adults, int Rooms)? stay) => new
    {
        hotel_no = Int(b, "hotelNo"),
        name = Str(b, "hotelName"),
        min_charge = Int(b, "hotelMinCharge"),
        review_average = Dbl(b, "reviewAverage"),
        review_count = Int(b, "reviewCount"),
        nearest_station = Str(b, "nearestStation"),
        access = Str(b, "access"),
        address = (Str(b, "address1") + Str(b, "address2")) is { Length: > 0 } addr ? addr : null,
        latitude = Dbl(b, "latitude"),
        longitude = Dbl(b, "longitude"),
        tel = Str(b, "telephoneNo"),
        parking = Str(b, "parkingInformation"),
        checkin_time = d is { } dd ? Str(dd, "checkinTime") : null,
        checkout_time = d is { } dd2 ? Str(dd2, "checkoutTime") : null,
        hotel_url = Str(b, "hotelInformationUrl"),
        plan_list_url = Str(b, "planListUrl"),
        plans = rooms?.Select(r => PlanView(r.Room, r.Charge, stay!.Value)).ToList(),
    };

    private static object PlanView(JsonElement r, JsonElement? c, (int Nights, int Adults, int Rooms) stay)
    {
        int? total = null, charge = null, perRoom = null;
        string? unit = null;
        if (c is { } cc)
        {
            total = Int(cc, "total");
            charge = Int(cc, "rakutenCharge");
            unit = Int(cc, "chargeFlag") switch { 0 => "per_person", 1 => "per_room", _ => null };
        }
        if (total is not null && stay.Rooms > 0) perRoom = total / stay.Rooms;
        return new
        {
            room_name = Str(r, "roomName"),
            plan_name = Str(r, "planName"),
            breakfast = Flag(r, "withBreakfastFlag"),
            dinner = Flag(r, "withDinnerFlag"),
            payment = Int(r, "payment") switch { 0 => "現地払い（現金）", 1 => "カード・現金", 2 => "カード", _ => null },
            point_rate = Int(r, "pointRate"),
            first_night = c is null ? null : new
            {
                date = Str(c.Value, "stayDate"),
                charge,
                charge_unit = unit,
                total,
                per_room = stay.Rooms > 1 ? perRoom : null,
            },
            stay_total_estimate = total is not null && stay.Nights > 1 ? total * stay.Nights : null,
            reserve_url = Str(r, "reserveUrl"),
        };
    }

    private static JsonElement? Find(JsonElement e, string name)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                if (e.TryGetProperty(name, out var v)) return v;
                foreach (var p in e.EnumerateObject())
                    if (p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array && Find(p.Value, name) is { } f) return f;
                break;
            case JsonValueKind.Array:
                foreach (var x in e.EnumerateArray())
                    if (Find(x, name) is { } f) return f;
                break;
        }
        return null;
    }

    private static IEnumerable<JsonElement> FindAll(JsonElement e, string name)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                {
                    if (p.Name == name) yield return p.Value;
                    else if (p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        foreach (var f in FindAll(p.Value, name)) yield return f;
                }
                break;
            case JsonValueKind.Array:
                foreach (var x in e.EnumerateArray())
                    foreach (var f in FindAll(x, name)) yield return f;
                break;
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString()!.Trim() is { Length: > 0 } s ? s : null,
                JsonValueKind.Number => v.GetRawText(),
                _ => null,
            }
            : null;

    private static int? Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.Number when v.TryGetInt32(out var i) => i,
                JsonValueKind.Number => (int)v.GetDouble(),
                JsonValueKind.String when int.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) => i,
                _ => null,
            }
            : null;

    private static double? Dbl(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.Number => v.GetDouble(),
                JsonValueKind.String when double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
                _ => null,
            }
            : null;

    private static bool? Flag(JsonElement e, string name) => Int(e, name) switch { 1 => true, 0 => false, _ => null };

    // ---- 入力の読み替え ----

    private static (DateOnly In, DateOnly Out) ParseStay(string checkin, string? checkout, int nights)
    {
        if (!DateOnly.TryParseExact(checkin.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var i))
            throw new McpException("checkin は YYYY-MM-DD で指定してください。");
        DateOnly o;
        if (!string.IsNullOrWhiteSpace(checkout))
        {
            if (!DateOnly.TryParseExact(checkout.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out o))
                throw new McpException("checkout は YYYY-MM-DD で指定してください。");
        }
        else o = i.AddDays(Math.Max(1, nights));
        if (o <= i) throw new McpException("checkout は checkin より後の日にしてください。");
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Jst).DateTime);
        if (i < today) throw new McpException($"checkin が過去の日付です（今日は {today:yyyy-MM-dd}）。");
        return (i, o);
    }

    private static string SortValue(string sort) => sort.Trim().ToLowerInvariant() switch
    {
        "cheap" or "+roomcharge" or "price" or "安い順" => "+roomCharge",
        "expensive" or "-roomcharge" or "高い順" => "-roomCharge",
        "standard" or "recommended" or "おすすめ順" or "" => "standard",
        _ => throw new McpException("sort は cheap, standard, expensive のどれかで指定してください。"),
    };

    private static string? SqueezeValue(string c) => Normalize(c) switch
    {
        "kinen" or "禁煙" or "禁煙ルーム" or "禁煙室" => "kinen",
        "breakfast" or "朝食" or "朝食付き" or "朝食あり" => "breakfast",
        "dinner" or "夕食" or "夕食付き" or "夕食あり" => "dinner",
        "daiyoku" or "大浴場" => "daiyoku",
        "onsen" or "温泉" => "onsen",
        "internet" or "インターネット" or "ネット" or "wifi" or "wi-fi" => "internet",
        "" => null,
        _ => throw new McpException($"conditions の「{c}」は使えません。禁煙, 朝食, 夕食, 大浴場, 温泉, インターネット のどれかにしてください。"),
    };

    /// <summary>全角英数を半角に、カタカナはそのまま、空白をまとめ、小文字にする。</summary>
    private static string Normalize(string s)
    {
        var n = s.Normalize(NormalizationForm.FormKC).ToLowerInvariant().Replace('　', ' ');
        return string.Join(' ', n.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}
