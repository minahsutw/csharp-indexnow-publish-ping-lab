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
