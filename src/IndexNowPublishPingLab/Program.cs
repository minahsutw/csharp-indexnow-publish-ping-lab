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
