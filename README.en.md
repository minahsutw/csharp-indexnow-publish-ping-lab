# [C#] IndexNow Response Handling and Pre-Send Checks: Do Not Resend After 200

![IndexNow Publish Ping](assets/cover.png)

中文版：[README.md](README.md)

I have been looking into notifying search engines when a new post is published instead of waiting for crawlers to find it. The key line in the IndexNow documentation is that a 200 only means the engine received the URL; it does not mean the page is indexed, and it guarantees nothing about ranking. The protocol is free, but Google does not support it, so it covers the Bing side of the world and replaces neither Sitemaps nor Search Console.

This note is about two engineering judgments. The first is which errors are worth catching locally before sending. My conclusion: only the combinations that are guaranteed to fail and that the remote error cannot localize. A host/URL mismatch is the clearest case — sent as-is it earns a generic 422 and a long debugging session, while a local check names the offending URL immediately. Key format and the batch size limit are the same kind of check: near-zero cost, one wasted round trip saved. Replicating every protocol rule locally, on the other hand, has no value; the remote side is authoritative, and local validation should only cover what prevents a useless request.

The second judgment is what to do after each status code. Neither 200 nor 202 should be resent: one means received, the other means key verification is still pending, and resending speeds up neither — it only builds toward a 429. A 403 or 422 is a configuration error; fix the key file or the host setting instead of retrying unchanged. A 429 is a backoff signal, and usually means too much was sent; submit only URLs that actually changed. This logic lives in `Interpret`, so callers get a next action rather than a bare status code.

To be clear about the boundary: this is a local stub simulation (placeholder key, example.com) covering payload construction, pre-send checks, and response interpretation. Key-file verification against a real site and actual crawl latency were not measured.

The core code is `src/IndexNowPublishPingLab/IndexNowClient.cs` (.NET 11, SDK 11.0.101, no extra NuGet packages):

```csharp
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// IndexNow 推送小工具
// 只做三件事: 檢查 key 與 URL、組 payload、判讀回應碼
// 真正送出時把 HttpClient 換成一般的就可以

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

    // 回應碼判讀
    public static IndexNowResult Interpret(HttpStatusCode status)
    {
        return (int)status switch
        {
            200 => new(200, "引擎收到 URL 了", "不用重送，等它自己決定要不要爬、要不要收錄", true),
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
        // BuildBatchPayload 會先驗 key 與 URL，不合法就丟例外
        var json = BuildBatchPayload(host, key, urls, keyLocation);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await http.PostAsync(endpoint, content, cancellationToken);
        return Interpret(response.StatusCode);
    }
}
```

The Console verification in `src/IndexNowPublishPingLab/Program.cs` keeps only the cases that support the two judgments above:

```csharp
using System.Net;
using System.Text.Json;

// Console 驗證：只留能支撐結論的案例，逐項印 PASS/FAIL 與實際值。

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

// 批次 payload：欄位正確，重複 URL 去重。
var payload = IndexNowClient.BuildBatchPayload(Host, Key, new[]
{
    "https://www.example.com/posts/new-post",
    "https://www.example.com/posts/updated-post",
    "https://www.example.com/posts/new-post",
});
using (var doc = JsonDocument.Parse(payload))
{
    var root = doc.RootElement;
    var count = root.GetProperty("urlList").GetArrayLength();
    Check("批次 payload 欄位正確",
        root.GetProperty("host").GetString() == Host
        && root.GetProperty("key").GetString() == Key
        && count == 2,
        $"host={root.GetProperty("host").GetString()}, urlList={count} (3 個輸入去重成 2)");
}

string BlockedBy(Action action)
{
    try { action(); return "沒有被擋"; }
    catch (ArgumentException ex) { return ex.Message; }
}

// 送出前擋下注定失敗的組合：host 不符、超過上限、key 不合法。
var tooMany = BlockedBy(() => IndexNowClient.BuildBatchPayload(Host, Key,
    Enumerable.Range(0, 10001).Select(i => $"https://www.example.com/posts/{i}")));
Check("超過 10000 個先擋下", tooMany.Contains("10000"), tooMany);

var badKey = BlockedBy(() => IndexNowClient.BuildBatchPayload(Host, "bad_key!",
    new[] { "https://www.example.com/posts/new-post" }));
Check("key 不合法先擋下", badKey.Contains("key 格式不合法"), badKey);

// host 不符時連送都不送，stub 應收到 0 次請求。
var guardStub = new StubHandler(HttpStatusCode.OK);
using (var http = new HttpClient(guardStub))
{
    var blocked = false;
    var message = "";
    try
    {
        await IndexNowClient.SubmitBatchAsync(http, Endpoint, Host, Key,
            new[] { "https://other.example.net/posts/new-post" });
    }
    catch (ArgumentException ex) { blocked = true; message = ex.Message; }
    Check("host 不符不送出", blocked && guardStub.RequestCount == 0,
        $"{message}；stub 收到 {guardStub.RequestCount} 次請求");
}

// stub 模擬回應碼，判讀與下一步。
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
    (HttpStatusCode.OK, "不用重送"),
    (HttpStatusCode.Accepted, "key 驗證還在等"),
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

// stub 收到的確實是 POST JSON。
var (_, lastStub) = await SubmitWithStub(HttpStatusCode.OK);
Check("stub 收到的請求正確",
    lastStub.LastMethod == HttpMethod.Post
    && lastStub.LastContentType == "application/json; charset=utf-8"
    && (lastStub.LastBody?.Contains("\"host\":\"www.example.com\"") ?? false),
    $"{lastStub.LastMethod} {lastStub.LastUri} content-type={lastStub.LastContentType} body={lastStub.LastBody}");

Console.WriteLine();
Console.WriteLine($"總結: {pass} PASS / {fail} FAIL，共 {pass + fail} 項");
return fail == 0 ? 0 : 1;

// 假的 HttpMessageHandler，回傳指定的狀態碼，並記下收到的請求。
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

Build: 0 warnings, 0 errors. Actual output:

```text
PASS  批次 payload 欄位正確: host=www.example.com, urlList=2 (3 個輸入去重成 2)
PASS  超過 10000 個先擋下: 一次最多 10000 個 URL，這次有 10001 個 (Parameter 'urls')
PASS  key 不合法先擋下: key 格式不合法，長度要 8 到 128，只允許英數字與連字號 (Parameter 'key')
PASS  host 不符不送出: URL 的 host 是 other.example.net，跟宣告的 host www.example.com 不符，送出去只會拿到 422: https://other.example.net/posts/new-post (Parameter 'urls')；stub 收到 0 次請求
PASS  stub 200 判讀: 200 -> 引擎收到 URL 了 / 不用重送，等它自己決定要不要爬、要不要收錄
PASS  stub 202 判讀: 202 -> URL 已收到，key 驗證還在等 / 確認根目錄的 {key}.txt 拿得到、內容就是 key，稍後再看
PASS  stub 403 判讀: 403 -> key 驗證失敗 / 多半是 key 檔找不到，或檔案內容跟 key 不符，先修 key 檔
PASS  stub 422 判讀: 422 -> URL 不屬於這個 host，或 key 不合規格 / 檢查 host 與每個 URL 是否同站，key 格式是否合法
PASS  stub 429 判讀: 429 -> 送太頻繁，可能被當成 spam / 停下來退避，只送真的有變更的 URL，不要全站重送
PASS  stub 收到的請求正確: POST https://api.indexnow.org/indexnow content-type=application/json; charset=utf-8 body={"host":"www.example.com","key":"replace-with-your-own-key-1234","urlList":["https://www.example.com/posts/new-post"]}

總結: 10 PASS / 0 FAIL，共 10 項
```

What remains open is how long after a 200 the engine actually crawls, and whether it indexes at all; the documentation promises neither, and a stub cannot answer it — that needs a real site. The URL scope restriction when keyLocation sits in a subdirectory is also unchecked here. My call is to get interpretation and pre-send checks right first, since neither depends on engine behavior, and let real-site data answer the crawl-latency question.

Reference: [IndexNow documentation](https://www.indexnow.org/en_gb/documentation), [IndexNow homepage](https://www.indexnow.org/) (checked 2026-12-18).

MIT License
