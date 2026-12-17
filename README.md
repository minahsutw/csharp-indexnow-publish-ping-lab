# [C#] 新文章發布後主動通知搜尋引擎: IndexNow 推送實測，200 不等於收錄

![IndexNow Publish Ping](assets/cover.png)

English version: [README.en.md](README.en.md)

最近在研究一件事
新文章發布之後，能不能不要等爬蟲慢慢發現，自己主動通知搜尋引擎

原本以為大概就是打一個 API，拿到 200 就代表收錄了
查了官方文件才發現不是這樣
200 只代表引擎收到 URL，不代表收錄，更不保證排名
這句話官方文件直接寫明，我覺得這才是整篇最值得筆記的地方

所以這次做一個最小實驗
用 C# 組 IndexNow 的推送請求，把注定失敗的組合先在送出前擋下
再用本機 stub 模擬 200 / 202 / 403 / 422 / 429，逐項判讀下一步該做什麼
全程不真的對外推送任何人的網址，key 用 placeholder，host 用 example.com

## 1. 先講清楚邊界

IndexNow 是公開協定，費用: 免費，協定本身不收費，也不用註冊帳號買額度（2026-12-18 查官方文件）
官方首頁列出的支援引擎是 Microsoft Bing、Naver、Seznam.cz、Yandex、Yep（2026-12-18 查證）
Google 不在這個名單裡，推送給 IndexNow 不會通知到 Google
Google 那邊還是要靠 Sitemap 跟 Search Console，兩條路分開處理
Exa、Perplexity 這類 Agent 搜尋引擎也沒有公開的 URL 提交入口
那種只能靠站內連結、外部連結，還有 robots.txt 放行，讓爬蟲自己找得到

還有一個使用邊界
只送真的有變更的 URL，新增、更新、刪除才送
不要每次發布就把全站重送一遍，送太頻繁會拿到 429，還可能被當成 spam

## 2. 案例設計

| 項目 | 內容 |
|---|---|
| 單一 URL | GET，url 參數要 URL-encode，附 key |
| 批次 URL | POST JSON，欄位 host、key、urlList，一次上限 10,000 個 |
| key 規則 | 長度 8 到 128，只允許 a-z、A-Z、0-9、連字號 |
| key 檔 | 放在網站根目錄，檔名 `{key}.txt`，內容就是 key 本身 |
| keyLocation | key 檔不在根目錄時才需要帶，選填 |
| 送出前檢查 | key 不合法、host 不符、空清單、超過 10,000 個，先擋下不送 |
| 回應判讀 | stub 模擬 200 / 202 / 400 / 403 / 422 / 429，給判讀與下一步 |
| 環境 | Ubuntu 24.04 x64，.NET SDK 11.0.101，TargetFramework net11.0，無額外 NuGet |

key 本來就是公開驗證用的，不是登入密碼
但範例還是用 placeholder，不放任何真站的 key，自己的 key 自己產生就好

## 3. 程式碼

核心就一個檔案 `src/IndexNowPublishPingLab/IndexNowClient.cs`，完整貼上

```csharp
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// IndexNow 推送小工具
// 只做三件事: 檢查 key 與 URL、組 payload、判讀回應碼
// 真正送出時把 HttpClient 換成一般的就可以
// 驗證時傳入 stub handler，完全不對外連線

public sealed record IndexNowResult(
    int StatusCode,
    string Meaning,
    string NextStep,
    bool Received);

public static class IndexNowClient
{
    public const int MaxUrlsPerPost = 10000;

    // 官方文件: key 長度 8 到 128，只允許 a-z A-Z 0-9 和連字號
    public static bool IsValidKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        if (key.Length < 8 || key.Length > 128) return false;
        foreach (var c in key)
        {
            var ok = c is >= 'a' and <= 'z'
                  || c is >= 'A' and <= 'Z'
                  || c is >= '0' and <= '9'
                  || c == '-';
            if (!ok) return false;
        }
        return true;
    }

    // 產生一把新的 key，32 個十六進位字元
    // key 檔要放在網站根目錄，檔名 {key}.txt，內容就是 key 本身
    public static string GenerateKey()
    {
        var bytes = RandomNumberGenerator.GetBytes(16);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static string KeyFileName(string key) => $"{key}.txt";

    // 單一 URL 用 GET，url 要 URL-encode
    public static string BuildSingleUrl(string endpoint, string url, string key)
    {
        if (!IsValidKey(key))
            throw new ArgumentException("key 格式不合法，長度要 8 到 128，只允許英數字與連字號", nameof(key));
        return $"{endpoint}?url={Uri.EscapeDataString(url)}&key={Uri.EscapeDataString(key)}";
    }

    // 送出前先擋下注定失敗的組合，省一次 422
    // 回傳去重後的 URL 清單，順序保留第一次出現的位置
    public static List<string> ValidateUrls(string host, IEnumerable<string> urls)
    {
        var list = urls
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => u.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (list.Count == 0)
            throw new ArgumentException("urlList 不能是空的", nameof(urls));
        if (list.Count > MaxUrlsPerPost)
            throw new ArgumentException($"一次最多 {MaxUrlsPerPost} 個 URL，這次有 {list.Count} 個", nameof(urls));

        foreach (var url in list)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new ArgumentException($"不是合法的 http/https URL: {url}", nameof(urls));
            if (!string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"URL 的 host 是 {uri.Host}，跟宣告的 host {host} 不符，送出去只會拿到 422: {url}", nameof(urls));
        }
        return list;
    }

    // 批次用 POST JSON: host、key、urlList，keyLocation 是選填
    public static string BuildBatchPayload(string host, string key, IEnumerable<string> urls, string? keyLocation = null)
    {
        if (!IsValidKey(key))
            throw new ArgumentException("key 格式不合法，長度要 8 到 128，只允許英數字與連字號", nameof(key));

        var list = ValidateUrls(host, urls);
        var payload = new Dictionary<string, object>
        {
            ["host"] = host,
            ["key"] = key,
        };
        if (!string.IsNullOrWhiteSpace(keyLocation))
            payload["keyLocation"] = keyLocation;
        payload["urlList"] = list;

        return JsonSerializer.Serialize(payload);
    }

    // 回應碼判讀，這段是整篇的重點
    // 200 只代表收到，不代表收錄，更不保證排名
    public static IndexNowResult Interpret(HttpStatusCode status)
    {
        return (int)status switch
        {
            200 => new(200, "引擎收到 URL 了", "不用重送，等它自己決定要不要爬、要不要收錄，200 不等於收錄", true),
            202 => new(202, "URL 已收到，key 驗證還在等", "確認根目錄的 {key}.txt 拿得到、內容就是 key，稍後再看", true),
            400 => new(400, "格式錯誤", "檢查 JSON 欄位與 URL 編碼，先不要原樣重送", false),
            403 => new(403, "key 驗證失敗", "多半是 key 檔找不到，或檔案內容跟 key 不符，先修 key 檔", false),
            422 => new(422, "URL 不屬於這個 host，或 key 不合規格", "檢查 host 與每個 URL 是否同站，key 格式是否合法", false),
            429 => new(429, "送太頻繁，可能被當成 spam", "停下來退避，只送真的有變更的 URL，不要全站重送", false),
            _ => new((int)status, "未預期的回應碼", "保留原始回應，查官方文件後再決定要不要重送", false),
        };
    }

    public static async Task<IndexNowResult> SubmitBatchAsync(
        HttpClient http,
        string endpoint,
        string host,
        string key,
        IEnumerable<string> urls,
        string? keyLocation = null,
        CancellationToken cancellationToken = default)
    {
        // BuildBatchPayload 會先驗 key 與 URL，不合法就丟例外，不會真的送出
        var json = BuildBatchPayload(host, key, urls, keyLocation);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await http.PostAsync(endpoint, content, cancellationToken);
        return Interpret(response.StatusCode);
    }
}
```

驗證在 `src/IndexNowPublishPingLab/Program.cs`，Console 直接印 PASS/FAIL，完整貼上

```csharp
using System.Net;
using System.Text.Json;

// Console 驗證，逐項印 PASS/FAIL 與實際值
// 全部用 stub handler 模擬回應，不真的對外推送任何人的網址
// key 用 placeholder，host 用 example.com

var pass = 0;
var fail = 0;

void Check(string name, bool ok, string actual)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}: {actual}");
    if (ok) pass++; else fail++;
}

const string Host = "www.example.com";
const string Key = "replace-with-your-own-key-1234";
const string Endpoint = "https://api.indexnow.org/indexnow";

// 1. key 產生與格式
var generated = IndexNowClient.GenerateKey();
Check("產生的 key 合法", IndexNowClient.IsValidKey(generated) && generated.Length == 32,
    $"len={generated.Length}, key={generated[..8]}...(只印前 8 碼)");
Check("placeholder key 合法", IndexNowClient.IsValidKey(Key), Key);
Check("太短的 key 被擋", !IndexNowClient.IsValidKey("abc123"), "abc123 len=6");
Check("含底線的 key 被擋", !IndexNowClient.IsValidKey("bad_key_123456"), "bad_key_123456");
Check("key 檔名", IndexNowClient.KeyFileName(Key) == $"{Key}.txt",
    IndexNowClient.KeyFileName(Key));

// 2. 單一 URL 的 GET 組法，url 要編碼
var single = IndexNowClient.BuildSingleUrl(Endpoint, "https://www.example.com/posts/hello world?a=1&b=2", Key);
Check("單一 URL 有編碼", single.Contains("url=https%3A%2F%2Fwww.example.com%2Fposts%2Fhello%20world%3Fa%3D1%26b%3D2"),
    single);

// 3. 批次 payload 格式
var payload = IndexNowClient.BuildBatchPayload(Host, Key, new[]
{
    "https://www.example.com/posts/new-post",
    "https://www.example.com/posts/updated-post",
    "https://www.example.com/posts/new-post", // 重複，應該被去重
});
using (var doc = JsonDocument.Parse(payload))
{
    var root = doc.RootElement;
    var count = root.GetProperty("urlList").GetArrayLength();
    Check("批次 payload 欄位正確",
        root.GetProperty("host").GetString() == Host
        && root.GetProperty("key").GetString() == Key
        && count == 2
        && !root.TryGetProperty("keyLocation", out _),
        $"host={root.GetProperty("host").GetString()}, urlList={count} (3 個輸入去重成 2)");
}

var payloadWithKeyLocation = IndexNowClient.BuildBatchPayload(Host, Key,
    new[] { "https://www.example.com/posts/new-post" },
    "https://www.example.com/myIndexNowKey.txt");
Check("keyLocation 有帶上", payloadWithKeyLocation.Contains("myIndexNowKey.txt"),
    payloadWithKeyLocation);

// 4. 送出前就擋下的失敗案例，這幾筆如果硬送，官方回的是 422 或 400
string BlockedBy(Action action)
{
    try { action(); return "沒有被擋"; }
    catch (ArgumentException ex) { return ex.Message; }
}

var mismatch = BlockedBy(() => IndexNowClient.BuildBatchPayload(Host, Key,
    new[] { "https://other.example.net/posts/new-post" }));
Check("host 不符先擋下", mismatch.Contains("422"), mismatch);

var empty = BlockedBy(() => IndexNowClient.BuildBatchPayload(Host, Key, Array.Empty<string>()));
Check("空清單先擋下", empty.Contains("不能是空的"), empty);

var tooMany = BlockedBy(() => IndexNowClient.BuildBatchPayload(Host, Key,
    Enumerable.Range(0, 10001).Select(i => $"https://www.example.com/posts/{i}")));
Check("超過 10000 個先擋下", tooMany.Contains("10000"), tooMany);

var badKey = BlockedBy(() => IndexNowClient.BuildBatchPayload(Host, "bad_key!",
    new[] { "https://www.example.com/posts/new-post" }));
Check("key 不合法先擋下", badKey.Contains("key 格式不合法"), badKey);

// 5. stub 模擬官方回應碼，判讀與下一步
// 這裡的 handler 只回假回應，不會真的連到 api.indexnow.org
async Task<(IndexNowResult Result, StubHandler Stub)> SubmitWithStub(HttpStatusCode status)
{
    var stub = new StubHandler(status);
    using var http = new HttpClient(stub);
    var result = await IndexNowClient.SubmitBatchAsync(http, Endpoint, Host, Key,
        new[] { "https://www.example.com/posts/new-post" });
    return (result, stub);
}

foreach (var (status, keyword) in new[]
{
    (HttpStatusCode.OK, "不等於收錄"),
    (HttpStatusCode.Accepted, "key 驗證還在等"),
    (HttpStatusCode.BadRequest, "格式錯誤"),
    (HttpStatusCode.Forbidden, "key 檔找不到"),
    (HttpStatusCode.UnprocessableEntity, "不屬於這個 host"),
    (HttpStatusCode.TooManyRequests, "送太頻繁"),
})
{
    var (result, stub) = await SubmitWithStub(status);
    var text = $"{result.Meaning} / {result.NextStep}";
    Check($"stub {(int)status} 判讀", text.Contains(keyword) && stub.RequestCount == 1,
        $"{(int)status} -> {text}");
}

// 6. stub 有收到正確的 POST 與 JSON
var (_, lastStub) = await SubmitWithStub(HttpStatusCode.OK);
Check("stub 收到的請求正確",
    lastStub.LastMethod == HttpMethod.Post
    && lastStub.LastContentType == "application/json; charset=utf-8"
    && (lastStub.LastBody?.Contains("\"host\":\"www.example.com\"") ?? false),
    $"{lastStub.LastMethod} {lastStub.LastUri} content-type={lastStub.LastContentType}");
Console.WriteLine($"     body: {lastStub.LastBody}");

// 7. host 不符時，連送都不送
var guardStub = new StubHandler(HttpStatusCode.OK);
using (var http = new HttpClient(guardStub))
{
    var blocked = false;
    try
    {
        await IndexNowClient.SubmitBatchAsync(http, Endpoint, Host, Key,
            new[] { "https://other.example.net/posts/new-post" });
    }
    catch (ArgumentException) { blocked = true; }
    Check("host 不符不送出", blocked && guardStub.RequestCount == 0,
        $"blocked={blocked}, stub 收到 {guardStub.RequestCount} 次請求");
}

Console.WriteLine();
Console.WriteLine($"總結: {pass} PASS / {fail} FAIL，共 {pass + fail} 項");
return fail == 0 ? 0 : 1;

// 假的 HttpMessageHandler，回傳指定的狀態碼，並記下收到的請求
sealed class StubHandler(HttpStatusCode status) : HttpMessageHandler
{
    public int RequestCount { get; private set; }
    public HttpMethod? LastMethod { get; private set; }
    public Uri? LastUri { get; private set; }
    public string? LastContentType { get; private set; }
    public string? LastBody { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        RequestCount++;
        LastMethod = request.Method;
        LastUri = request.RequestUri;
        LastContentType = request.Content?.Headers.ContentType?.ToString();
        LastBody = request.Content is null
            ? null
            : await request.Content.ReadAsStringAsync(cancellationToken);
        return new HttpResponseMessage(status);
    }
}
```

## 4. 驗證案例清單

| # | 案例 | 測什麼 |
|---|---|---|
| 1 | 產生的 key 合法 | 產生 32 字元 key，長度與字元集都符合官方規則 |
| 2 | placeholder key 合法 | 範例用的 placeholder 本身也要合規 |
| 3 | 太短的 key 被擋 | 6 字元 key 不合法 |
| 4 | 含底線的 key 被擋 | 底線不在允許字元集裡 |
| 5 | key 檔名 | 檔名是 `{key}.txt` |
| 6 | 單一 URL 有編碼 | 空白、問號、& 都被 URL-encode |
| 7 | 批次 payload 欄位正確 | host、key、urlList 正確，重複 URL 去重成 2 個 |
| 8 | keyLocation 有帶上 | 有給 keyLocation 時 payload 要帶這個欄位 |
| 9 | host 不符先擋下 | URL 是別站的，送出前就擋，對應官方 422 成因 |
| 10 | 空清單先擋下 | urlList 不能是空的 |
| 11 | 超過 10000 個先擋下 | 10,001 個 URL 超過官方上限 |
| 12 | key 不合法先擋下 | payload 組裝階段就丟例外 |
| 13 | stub 200 判讀 | 收到不等於收錄，不要重送 |
| 14 | stub 202 判讀 | URL 已收到，key 驗證還在等 |
| 15 | stub 400 判讀 | 格式錯誤，先修格式 |
| 16 | stub 403 判讀 | key 檔找不到或內容不符 |
| 17 | stub 422 判讀 | URL 不屬於這個 host，或 key 不合規格 |
| 18 | stub 429 判讀 | 送太頻繁，退避並只送有變更的 URL |
| 19 | stub 收到的請求正確 | POST、JSON content-type、body 欄位正確 |
| 20 | host 不符不送出 | 被擋下時 stub 收到 0 次請求 |

## 5. 實測結果

build 結果: 0 Warning、0 Error
Console 驗證實際輸出整段貼上，產生的 key 每跑一次都不同，這裡只印前 8 碼

```text
PASS  產生的 key 合法: len=32, key=5962ffaf...(只印前 8 碼)
PASS  placeholder key 合法: replace-with-your-own-key-1234
PASS  太短的 key 被擋: abc123 len=6
PASS  含底線的 key 被擋: bad_key_123456
PASS  key 檔名: replace-with-your-own-key-1234.txt
PASS  單一 URL 有編碼: https://api.indexnow.org/indexnow?url=https%3A%2F%2Fwww.example.com%2Fposts%2Fhello%20world%3Fa%3D1%26b%3D2&key=replace-with-your-own-key-1234
PASS  批次 payload 欄位正確: host=www.example.com, urlList=2 (3 個輸入去重成 2)
PASS  keyLocation 有帶上: {"host":"www.example.com","key":"replace-with-your-own-key-1234","keyLocation":"https://www.example.com/myIndexNowKey.txt","urlList":["https://www.example.com/posts/new-post"]}
PASS  host 不符先擋下: URL 的 host 是 other.example.net，跟宣告的 host www.example.com 不符，送出去只會拿到 422: https://other.example.net/posts/new-post (Parameter 'urls')
PASS  空清單先擋下: urlList 不能是空的 (Parameter 'urls')
PASS  超過 10000 個先擋下: 一次最多 10000 個 URL，這次有 10001 個 (Parameter 'urls')
PASS  key 不合法先擋下: key 格式不合法，長度要 8 到 128，只允許英數字與連字號 (Parameter 'key')
PASS  stub 200 判讀: 200 -> 引擎收到 URL 了 / 不用重送，等它自己決定要不要爬、要不要收錄，200 不等於收錄
PASS  stub 202 判讀: 202 -> URL 已收到，key 驗證還在等 / 確認根目錄的 {key}.txt 拿得到、內容就是 key，稍後再看
PASS  stub 400 判讀: 400 -> 格式錯誤 / 檢查 JSON 欄位與 URL 編碼，先不要原樣重送
PASS  stub 403 判讀: 403 -> key 驗證失敗 / 多半是 key 檔找不到，或檔案內容跟 key 不符，先修 key 檔
PASS  stub 422 判讀: 422 -> URL 不屬於這個 host，或 key 不合規格 / 檢查 host 與每個 URL 是否同站，key 格式是否合法
PASS  stub 429 判讀: 429 -> 送太頻繁，可能被當成 spam / 停下來退避，只送真的有變更的 URL，不要全站重送
PASS  stub 收到的請求正確: POST https://api.indexnow.org/indexnow content-type=application/json; charset=utf-8
     body: {"host":"www.example.com","key":"replace-with-your-own-key-1234","urlList":["https://www.example.com/posts/new-post"]}
PASS  host 不符不送出: blocked=True, stub 收到 0 次請求

總結: 20 PASS / 0 FAIL，共 20 項
```

20 項全過
其中我自己最在意的是第 9 跟第 20 項
host 打錯這種事，硬送出去就是一個 422，還要回頭查半天
在自己程式裡先擋下，錯誤訊息直接寫明哪個 URL 跟 host 不符，省事很多

## 6. 限制

這次全部是 stub 模擬，沒有真的打官方 endpoint
所以 payload 格式跟判讀邏輯有驗證到，但真站的 key 檔驗證、引擎實際爬取速度，這篇沒有測
200 之後到底多久被爬、會不會收錄，官方沒有保證，我也不猜
keyLocation 放在子目錄時，能送的 URL 範圍會被 key 檔位置限制，這篇只驗證欄位有帶上，沒做範圍檢查
正式上線前，建議先用自己站的一個新 URL 試送，確認 key 檔拿得到，再接上發布流程

## 7. 一些我的想法

IndexNow 值得接，理由很單純: 免費、協定簡單、發布當下就能通知
但心態要放對，它是通知，不是收錄保證
把 200 當成已收錄來回報，是我這次查文件前差點犯的錯，筆記一下
下一步想測的是接上真站發布流程後，從推送到 Bing 實際來爬的時間差
那個要拿自己的站測，數字才算數

## Reference

- IndexNow 官方文件（2026-12-18 查證）: https://www.indexnow.org/en_gb/documentation
- IndexNow 官方首頁，支援引擎名單（2026-12-18 查證）: https://www.indexnow.org/
- 費用: 免費，IndexNow 協定本身不收費（2026-12-18 查官方文件）

MIT License
