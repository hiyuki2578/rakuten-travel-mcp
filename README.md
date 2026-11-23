# rakuten-travel-mcp

楽天トラベルで、泊まる日・人数・場所を指定して空室のある宿と料金（宿泊プランごと）を探す MCP サーバー（stdio）。出張の宿探し用。
楽天ウェブサービスの公式 API（楽天トラベル空室検索 API・キーワード検索 API・地区コード API）を使う。

> [!IMPORTANT]
> **非公式**のツールです。楽天グループ株式会社とは関係がありません。
> 予約はしません。検索結果の予約ページの URL（`reserve_url`）を開いて、楽天トラベルで予約してください。
> 利用には楽天ウェブサービスのアプリ登録（無料）が必要です。API の利用規約に従って使ってください。

## ツール

| ツール | 内容 |
|---|---|
| `search_vacant_hotels` | チェックイン日・泊数（またはチェックアウト日）・人数・部屋数と場所から、予約できる空室のある宿を探す。宿ごとに条件に合う宿泊プランを最大 3 件、1 泊目の料金・食事の有無・支払い方法・予約ページの URL つきで返す。既定は料金が安い順 |
| `search_hotels` | 施設名・地名・チェーン名などのキーワードで宿を探す（「アパホテル 博多」など）。空室は分からず、最安料金の目安だけ。返した `hotel_no` を `search_vacant_hotels` に渡すとその宿の空室が分かる |
| `search_areas` | 楽天トラベルの地区（都道府県 > 市・地域 > 駅周辺など）を名前で探す |

`search_vacant_hotels` の場所の指定は次のどれか 1 つ:

| 引数 | 例 | 内容 |
|---|---|---|
| `area` | `博多`、`那覇`、`fukuoka/fukuoka/A` | 地名か、`search_areas` の `code`。楽天の地区は「下に細かい地区があるときはいちばん下まで指定する」決まりなので、福岡市のように下に地区がある地名だと候補を返す |
| `latitude` / `longitude` / `radius_km` | `33.5902`, `130.4207`, `1` | 世界測地系の度。半径は 0.1〜3.0 km。訪問先の近くで探すとき |
| `hotel_nos` | `[12345, 67890]` | 楽天の施設番号（最大 15 軒）。泊まりたい宿が決まっているとき |

ほかの主な引数: `checkin`（必須、`YYYY-MM-DD`）、`checkout` か `nights`、`adults`、`rooms`、`max_charge` / `min_charge`（円）、
`conditions`（`禁煙`, `朝食`, `夕食`, `大浴場`, `温泉`, `インターネット`）、`sort`（`cheap` 既定 / `standard` / `expensive`）、`limit`（1〜30）、`page`。

### 料金の読み方

- 楽天の空室検索 API が返す料金は **1 泊目の分だけ**（`first_night`）。税・サービス料込み。
  - `charge` は 1 泊目の楽天料金で、`charge_unit` が `per_person` なら 1 人あたり、`per_room` なら 1 室あたり。
  - `total` は 1 泊目の合計（人数・部屋数の分）。
- 2 泊以上のときの `stay_total_estimate` は「1 泊目の `total` × 泊数」の**目安**。曜日によって料金が違うことがあるので、正しい合計は `reserve_url` の予約ページで確かめる。
- `min_charge`（宿の最安料金）は 1 部屋 1 泊あたりの目安で、空室の有無とは関係ない。

公式の API に負担をかけないよう、API は 1 本ずつ 1.2 秒以上空けて呼び（429 が返ったら待って 2 回まで再試行）、地区コードは 24 時間、検索結果は 5 分覚えておく。

## 楽天ウェブサービスの登録（アプリ ID と Access Key の発行）

2026 年の刷新で、API を呼ぶには **アプリ ID（UUID 形式）と Access Key（`pk_` で始まる）の両方**が要るようになった。以前の数字だけのアプリ ID は使えない。

1. 楽天会員でログインして [楽天ウェブサービスのアプリ一覧](https://webservice.rakuten.co.jp/app/list) を開き、アプリを新規作成する。
2. アプリ名・用途などを入れ、アプリの種類を選ぶ。どちらでも動くように作ってある:
   - **バックエンドサービス**: 許可する IP アドレス（最大 9 個）で認証する。自宅など決まった場所から使うならこちら。
     ただし出先（ホテル・テザリング）では IP が変わって 403 になるので、出張中にも使うなら次の Web アプリケーションのほうが楽。
   - **Web アプリケーション**: 許可 Web サイト（ドメイン）で認証し、リクエストの Referer / Origin がそのドメインと合っている必要がある。
     自分の持っているドメイン（例: `example.github.io`）を許可 Web サイトに登録し、同じ URL を環境変数 `RAKUTEN_REFERER` に入れる。
3. 作成すると **アプリ ID** と **Access Key** が表示される。Access Key は画面で途中まで省略されることがあるので、コピーボタンで全文（46 文字程度）をコピーする。
4. 下の「Claude Code」の手順で、環境変数として渡す。アプリ ID と Access Key は同じアプリのものを組にする（別のアプリのものとは組み合わせられない）。

アプリ ID・Access Key はリポジトリやコードには書かない（環境変数で渡すだけ）。

## 使い方

[mise](https://mise.jdx.dev/) で .NET SDK を入れてビルドする。

```sh
mise install
mise run publish   # ./dist/rakuten-travel-mcp（.NET ランタイム不要の単一バイナリ）
```

### Claude Code

バックエンドサービスで登録したとき:

```sh
claude mcp add rakuten-travel --scope user -e RAKUTEN_APP_ID=アプリID -e RAKUTEN_ACCESS_KEY=AccessKey -- "$PWD/dist/rakuten-travel-mcp"
```

Web アプリケーションで登録したとき（`RAKUTEN_REFERER` は許可 Web サイトに登録したドメインの URL）:

```sh
claude mcp add rakuten-travel --scope user -e RAKUTEN_APP_ID=アプリID -e RAKUTEN_ACCESS_KEY=AccessKey -e RAKUTEN_REFERER=https://example.github.io/ -- "$PWD/dist/rakuten-travel-mcp"
```

### 環境変数

| 変数 | 必須 | 内容 |
|---|---|---|
| `RAKUTEN_APP_ID` | ✔ | アプリ ID |
| `RAKUTEN_ACCESS_KEY` | ✔ | Access Key（`accessKey` ヘッダーで送る） |
| `RAKUTEN_REFERER` | | アプリの種類が Web アプリケーションのとき、許可 Web サイトの URL。Referer と Origin ヘッダーで送る |
| `RAKUTEN_AFFILIATE_ID` | | 楽天アフィリエイト ID。入れると予約ページの URL がアフィリエイト URL になる |
| `RAKUTEN_BASE_URL` | | 接続先（既定 `https://openapi.rakuten.co.jp/engine/api/Travel`）。テストのときモックサーバーに向ける |

### うまくいかないとき

| 症状 | 確かめること |
|---|---|
| 「アプリ ID と Access Key が設定されていません」 | `claude mcp add` の `-e` を付け忘れていないか |
| 403 `Invalid Access Key` | Access Key を全文コピーしたか、アプリ ID と同じアプリの Access Key か |
| 403 / 503（キーは正しいのに） | バックエンドサービスなら今の IP アドレスが許可 IP に入っているか。Web アプリケーションなら `RAKUTEN_REFERER` が許可 Web サイトと合っているか |
| 429 | 短い間に呼びすぎ。少し待つ |

## しくみ

- 楽天トラベル空室検索 API（`VacantHotelSearch/20170426`）を `searchPattern=0`（施設ごと。施設あたり最大 3 プラン）、`datumType=1`（世界測地系・度）で呼ぶ。
- 地名は地区コード API（`GetAreaClass/20131024`）の一覧から探して、大・中・小・細区分のコードに読み替える。
  地区コード API の応答は、区分のコードのオブジェクトと子の区分の配列が同じ配列に並ぶ形なので、文書の順にたどって平らにしている。
- 応答の `hotels` の各要素も、`hotelBasicInfo`・`hotelDetailInfo`・`roomInfo`（その中に `roomBasicInfo` と `dailyCharge`）が別々のオブジェクトに分かれて並ぶので、名前で探して組み立てる。
- 該当なしのとき API は 404 `not_found` を返すので、空の結果として扱う。
