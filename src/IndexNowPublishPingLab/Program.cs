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
