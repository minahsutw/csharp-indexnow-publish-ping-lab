# [C#] Ping Search Engines on Publish with IndexNow — and Why 200 Does Not Mean Indexed

![IndexNow Publish Ping](assets/cover.png)

中文版: [README.md](README.md)

I was looking into a simple question recently:
after publishing a new post, can I notify search engines myself instead of waiting for crawlers to notice?

I assumed it was just one API call, and a 200 meant the page was indexed.
The official documentation says otherwise.
A 200 only means the engine received the URL. It does not mean indexed, and it does not promise any ranking.
That one sentence is the most useful note in this whole experiment.

So here is a minimal lab.
Build IndexNow requests in C#, reject combinations that are doomed to fail before sending,
and use a local stub to simulate 200 / 202 / 403 / 422 / 429 responses with a reading of what to do next.
Nothing is actually pushed anywhere. The key is a placeholder and the host is example.com.

## 1. The honest boundary first

IndexNow is an open protocol. Price: free. The protocol itself charges nothing and needs no paid quota (official docs checked 2026-12-18).
The official home page lists support from Microsoft Bing, Naver, Seznam.cz, Yandex, and Yep (checked 2026-12-18).
Google is not on that list. An IndexNow ping never reaches Google.
For Google, keep using a sitemap and Search Console. Two separate channels.
Agent search engines such as Exa and Perplexity have no public URL submission endpoint either.
For those, internal links, external seed links, and a permissive robots.txt are what you have.

One more boundary:
only submit URLs that actually changed — added, updated, or deleted.
Do not resubmit the whole site on every publish. Push too often and you get a 429, possibly treated as spam.

## 2. Lab design

| Item | Detail |
|---|---|
| Single URL | GET, the url parameter is URL-encoded, plus the key |
| Batch | POST JSON with host, key, urlList, up to 10,000 URLs per post |
| Key rules | 8 to 128 characters, only a-z, A-Z, 0-9, and dashes |
| Key file | Hosted at the site root as `{key}.txt`, containing the key itself |
| keyLocation | Optional, only when the key file is not at the root |
| Pre-send checks | Bad key, host mismatch, empty list, over 10,000 URLs: blocked before sending |
| Response reading | Stub-simulated 200 / 202 / 400 / 403 / 422 / 429 with meaning and next step |
| Environment | Ubuntu 24.04 x64, .NET SDK 11.0.101, TargetFramework net11.0, no extra NuGet packages |

The key is a public ownership proof, not a login password.
The sample still uses a placeholder. Generate your own key for your own site.

## 3. Code

The core is one file, `src/IndexNowPublishPingLab/IndexNowClient.cs`, in full:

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

Verification lives in `src/IndexNowPublishPingLab/Program.cs` and prints PASS/FAIL to the Console, in full:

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

## 4. Verification cases

| # | Case | What it checks |
|---|---|---|
| 1 | Generated key is valid | A generated 32-character key matches the official rules |
| 2 | Placeholder key is valid | The sample placeholder itself is legal |
| 3 | Too-short key rejected | A 6-character key is invalid |
| 4 | Underscore key rejected | Underscore is not in the allowed character set |
| 5 | Key file name | The file name is `{key}.txt` |
| 6 | Single URL is encoded | Spaces, ?, and & are URL-encoded |
| 7 | Batch payload fields | host, key, urlList correct; duplicate URL deduplicated to 2 |
| 8 | keyLocation included | The field is present when provided |
| 9 | Host mismatch blocked | A URL from another host is blocked pre-send, the official 422 cause |
| 10 | Empty list blocked | urlList must not be empty |
| 11 | Over 10,000 blocked | 10,001 URLs exceed the official limit |
| 12 | Bad key blocked | Payload building throws before anything is sent |
| 13 | Stub 200 reading | Received is not indexed; do not resend |
| 14 | Stub 202 reading | URL received, key validation pending |
| 15 | Stub 400 reading | Invalid format; fix the format first |
| 16 | Stub 403 reading | Key file not found, or its content does not match |
| 17 | Stub 422 reading | URL does not belong to the host, or key breaks the schema |
| 18 | Stub 429 reading | Too frequent; back off, send only changed URLs |
| 19 | Stub received the right request | POST, JSON content type, correct body fields |
| 20 | Host mismatch sends nothing | The stub received 0 requests when blocked |

## 5. Results

Build: 0 warnings, 0 errors.
Full Console output below. The generated key differs every run, so only its first 8 characters are printed.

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

All 20 cases pass.
The two I care about most are cases 9 and 20.
A mistyped host sent blindly earns you a 422 and a debugging session.
Blocking it in your own code, with the offending URL named in the error, is much cheaper.

## 6. Limits

Everything here is stub-simulated. The real endpoint was never called.
Payload shape and response reading are verified; real key-file validation and actual crawl timing are not measured in this lab.
How long after a 200 an engine crawls, and whether it indexes at all, is not guaranteed by the protocol, and I will not guess.
When keyLocation sits in a subdirectory, the submittable URL range is limited by that location. This lab only checks the field is sent, not the range.
Before wiring this into production, test with one new URL on your own site and confirm the key file is reachable.

## 7. My take

IndexNow is worth wiring up: free, simple, and it notifies at publish time.
Just keep the expectation right. It is a notification, not an indexing guarantee.
Reporting a 200 as "indexed" is exactly the mistake I almost made before reading the docs.
Next I want to measure, on a real site, the gap between the ping and Bing actually crawling. That number needs a real site to mean anything.

## Reference

- IndexNow official documentation (checked 2026-12-18): https://www.indexnow.org/en_gb/documentation
- IndexNow official home page, participating engines (checked 2026-12-18): https://www.indexnow.org/
- Price: free. The IndexNow protocol itself charges nothing (official docs checked 2026-12-18).

MIT License
