using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using System.Text.RegularExpressions;
using System.Linq;

public class Chat
{
private const string siteId = "hatsuho01.sharepoint.com,d99d41e6-c53c-44cb-a3d0-249fd6080c4e,e8dc368f-a557-4864-ad0e-9b2054c36b72";
private const string driveId = "b!5kGd2TzFy0Sj0CSf1ggMTo823OhXpWRIrQ6bIFTDa3I2FzkOBjEeRJVG3I4vEsit";

static Dictionary<string, string>? _dictCache;
static Dictionary<string, string>? _orgCache;

private static readonly HttpClient http = new HttpClient();
    [Function("chat")]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", "options")] HttpRequestData req)
    {
        try
        {
            Console.WriteLine("=== START FUNCTION ===");

            var response = req.CreateResponse(HttpStatusCode.OK);

            // ✅ CORS
            response.Headers.Add("Access-Control-Allow-Origin", "*");
            response.Headers.Add("Access-Control-Allow-Methods", "GET,POST,OPTIONS");
            response.Headers.Add("Access-Control-Allow-Headers", "Content-Type");

            if (req.Method == "OPTIONS")
                return response;

            // =========================
            // ✅ ① 入力受け取り
            // =========================
            var body = await new StreamReader(req.Body, Encoding.UTF8).ReadToEndAsync();
            Console.WriteLine("RAW BODY: " + body);

            using var doc = JsonDocument.Parse(body);
            var input = doc.RootElement;

            string message = "";
            if (input.TryGetProperty("message", out var msgProp))
            {
                message = msgProp.GetString() ?? "";
            }

            Console.WriteLine($"QUERY: {message}");

            // ✅ user取得
            UserInfo? user = null;

            if (input.TryGetProperty("user", out var userProp))
            {
                try
                {
                    user = userProp.Deserialize<UserInfo>(
                        new JsonSerializerOptions
                        {
                            PropertyNameCaseInsensitive = true
                        }
                    );
                }
                catch (Exception ex)
                {
                    Console.WriteLine("user deserialize error: " + ex.Message);
                }
            }

            Console.WriteLine("USER: " + JsonSerializer.Serialize(user));


        // =========================
        // ✅ ② sourceType
        // =========================

        List<string> typesList = new List<string>();

        if (input.TryGetProperty("sourceTypes", out var typeProp))
        {
            Console.WriteLine("sourceTypes raw: " + typeProp.ToString());

            typesList = typeProp.EnumerateArray()
                .Select(x => x.GetString()!)
                .Where(x => !string.IsNullOrEmpty(x))
                .ToList();
        }

        var typeFilter = typesList.Any()
            ? string.Join(" or ", typesList.Select(t => $"sourceType eq '{t}'"))
            : "true";

        // =========================
        // ✅ ③ 権限制御フィルタ
        // =========================

        if (user == null)
        {
            await response.WriteStringAsync(
                JsonSerializer.Serialize(new {
                    answer = "ユーザー情報が取得できません",
                })
            );
            return response;
        }

        var authFilter = BuildFilter(user);

        // ✅ 最終フィルタ
        var finalFilter =
            "(" + typeFilter + ") and " + authFilter;

        bool debugNoFilter = Environment.GetEnvironmentVariable("DEBUG_NO_FILTER") == "true";
        if (debugNoFilter)
        {
            finalFilter = "true";
        }

        // =========================
        // ② AI Search
        // =========================
        var searchUrl = "https://chatbot-ai-search2.search.windows.net/indexes/chatbot-index/docs/search?api-version=2021-04-30-Preview";

        object searchBody;

        if (typesList.Contains("tel"))
        {
            searchBody = new
            {
                search = "*",
                top = 1,
                filter = "(sourceType eq 'tel') and (personNameExact eq '" + message + "') and (" + authFilter + ")"
            };
        }
        else
        {
            // ✅ ① 辞書＋組織で正規化
            // ✅ 初回だけ読み込み
			if (_dictCache == null)
			{
			    try
			    {
			        Console.WriteLine("▼ 辞書取得開始");

			        var dictCsv = await GetCsv("1.moto/__辞書.csv");

			        _dictCache = BuildDictionary(dictCsv);

			        Console.WriteLine($"▼ 辞書件数: {_dictCache.Count}");
			    }
			    catch (Exception ex)
			    {
			        Console.WriteLine("🔥 辞書ロード失敗: " + ex.Message);
			        _dictCache = new Dictionary<string, string>();
			    }
			}

			if (_orgCache == null)
			{
			    try
			    {
			        Console.WriteLine("▼ 組織辞書取得開始");

			        var orgCsv = await GetCsv("1.moto/__組織マスタ_2.OrgSynonyms.csv");

			        _orgCache = BuildOrgDictionary(orgCsv);

			        Console.WriteLine($"▼ 組織辞書件数: {_orgCache.Count}");
			    }
			    catch (Exception ex)
			    {
			        Console.WriteLine("🔥 組織辞書ロード失敗: " + ex.Message);
			        _orgCache = new Dictionary<string, string>();
			    }
			}

            // ✅ 正規化
            message = NormalizeMessage(message, _dictCache, _orgCache);
            var searchQuery = ExpandQuery(message, _dictCache);

            // ✅ 検索用文字列
            var search = Regex.Replace(searchQuery, "[\\._()]", " ");

            searchBody = new
            {
                search = search,
                top = 20,
                queryType = "full",
                searchMode = "any",
                searchFields = "title,content",
                filter = finalFilter
            };
            Console.WriteLine("SEARCH BODY: " + JsonSerializer.Serialize(searchBody));
            Console.WriteLine("FINAL FILTER = " + finalFilter);
        }

        var searchReq = new HttpRequestMessage(HttpMethod.Post, searchUrl);
        searchReq.Headers.Add("api-key", Environment.GetEnvironmentVariable("SEARCH_KEY"));
        searchReq.Content = new StringContent(
            JsonSerializer.Serialize(searchBody),
            Encoding.UTF8,
            "application/json"
        );

        JsonElement searchData;
        var searchRes = await http.SendAsync(searchReq);
        var searchJson = await searchRes.Content.ReadAsStringAsync();
        if (!searchRes.IsSuccessStatusCode)
        {
            Console.WriteLine("SEARCH ERROR: " + searchRes.StatusCode);
            searchData = JsonDocument.Parse("{\"value\":[]}").RootElement;
        }
        else
            try
            {
                searchData = JsonSerializer.Deserialize<JsonElement>(searchJson);
            }
            catch (Exception ex)
            {
                Console.WriteLine("search JSON parse error: " + searchJson);
                searchData = JsonDocument.Parse("{\"value\":[]}").RootElement;
            }

        // ✅ 検索結果テキスト結合
        var contents = "";
        var sources = new List<object>();
        string answer = "";

        if (searchData.TryGetProperty("value", out var results))
        {
            // ✅ ① 並び替え
            var keywords = message.Replace("　"," ").Split(" ");

            var sorted = results.EnumerateArray()
                .OrderByDescending(r =>
                {
                    var type = r.GetProperty("sourceType").GetString() ?? "";
                    var title = r.GetProperty("title").GetString() ?? "";
                    var originalLink = r.TryGetProperty("originalLink", out var o)
                        ? o.GetString() ?? ""
                        : "";

                    int score = 0;

                    if (type == "library" && originalLink.Contains("規定集"))
                        score += 2000;
                    else if (type == "library")
                        score += 500;
                    else if (type == "manual")
                        score += 200;

                    if (type == "info" && title.StartsWith("重要"))
                        score += 1000;

                    score += keywords.Count(k => title.Contains(k)) * 20;

                    return score;
                })
                .ThenByDescending(r =>
                {
                    if (r.TryGetProperty("lastModified", out var d))
                    {
                        if (DateTime.TryParse(d.GetString(), out var dt))
                            return dt;
                    }
                    return DateTime.MinValue;
                })
                .ToList();


            // ✅ ★ここでログ出力
            int i = 1;
            foreach (var r in sorted)
            {
                var type = r.GetProperty("sourceType").GetString() ?? "";
                var title = r.GetProperty("title").GetString() ?? "";
                var originalLink = r.TryGetProperty("originalLink", out var o)
                    ? o.GetString() ?? ""
                    : "";

                int score = 0;

                if (type == "library" && originalLink.Contains("規定集"))
                    score += 2000;
                else if (type == "library")
                    score += 500;
                else if (type == "manual")
                    score += 200;

                if (type == "info" && title.StartsWith("重要"))
                    score += 1000;

                score += keywords.Count(k => title.Contains(k)) * 20;

                Console.WriteLine($"{i++}. SCORE={score,5} | {title}");
            }

            int count = 0;
            foreach (var result in sorted)
            {
                if (count >= 7) break;

                var contentText = result.GetProperty("content").GetString();
                if (string.IsNullOrEmpty(contentText)) continue;

                contents += contentText + "\n";

                var path = result.TryGetProperty("path", out var p)
                    ? p.GetString()
                    : "";

                sources.Add(new {
                    title = result.GetProperty("title").GetString(),
                    link = result.GetProperty("link").GetString(),
                    sourceType = result.GetProperty("sourceType").GetString(),
                    lastModified = result.GetProperty("lastModified").GetString(),
                    path = path
                });

                count++;
            }

        }

        // =========================
        // ③ OpenAI呼び出し（Azure OpenAI）
        // =========================
        var openaiUrl = Environment.GetEnvironmentVariable("OPENAI_ENDPOINT")
                         + "/openai/deployments/"
                         + Environment.GetEnvironmentVariable("OPENAI_DEPLOYMENT")
                         + "/chat/completions?api-version=2024-02-15-preview";

        var prompt = $@"
あなたは社内QAボットです。
以下の情報を元に、質問に対して簡潔に回答してください。
・必ず箇条書きで回答すること
・推測はしないこと
・情報に無いことは「該当する情報が見当たりません」と答える

### 情報
{contents}

### 質問
{message}
";

        var openaiBody = new
        {
            messages = new[]
            {
                new { role = "system", content = "あなたは社内QAボットです。" },
                new { role = "user", content = prompt }
            },
            temperature = 0.2
        };

        var openaiReq = new HttpRequestMessage(HttpMethod.Post, openaiUrl);
        openaiReq.Headers.Add("api-key", Environment.GetEnvironmentVariable("OPENAI_KEY"));
        openaiReq.Content = new StringContent(
            JsonSerializer.Serialize(openaiBody),
            Encoding.UTF8,
            "application/json"
        );

        try
        {
            var openaiRes = await http.SendAsync(openaiReq);
            var openaiJson = await openaiRes.Content.ReadAsStringAsync();

            var openaiData = JsonSerializer.Deserialize<JsonElement>(openaiJson);

            if (openaiData.TryGetProperty("choices", out var choices))
            {
                var content = choices[0]
                    .GetProperty("message")
                    .GetProperty("content")
                    .GetString();

                answer = content ?? "回答取得できませんでした";
            }
            else
            {
                answer = "OpenAIエラー: " + openaiJson;
            }
        }
        catch (Exception)
        {
            answer = "例外が発生しました";
        }

        // ✅ 最後に1回だけ返す（重要）
        await response.WriteStringAsync(
            JsonSerializer.Serialize(new {
                answer = answer,
                sources = sources
            })
        );

        return response;

    }
    catch (Exception ex)
    {
        Console.WriteLine("🔥 例外発生: " + ex.ToString());

        var errorResponse = req.CreateResponse(HttpStatusCode.InternalServerError);
        await errorResponse.WriteStringAsync("ERROR: " + ex.Message);
        return errorResponse;
    }
    }

    private string BuildFilter(UserInfo user)
    {
        var filters = new List<string>();

        // ALL
        filters.Add("accessScope eq 'ALL'");

        // GROUP
        if (user.PublicGroups?.Any() == true)
        {
            var grp = string.Join(" or ",
                user.PublicGroups.Select(g => $"g eq '{Escape(g)}'"));
            filters.Add($"(accessScope eq 'GROUP' and allowedPublicGroups/any(g: ({grp})))");
        }

        // POSITION
        if (user.Positions?.Any() == true)
        {
            var pos = string.Join(" or ",
                user.Positions.Select(p => $"p eq '{Escape(p)}'"));
            filters.Add($"(accessScope eq 'POSITION' and allowedPositions/any(p: ({pos})))");
        }

        // ORG
        if (user.OrgGroups?.Any() == true)
        {
            var org = string.Join(" or ",
                user.OrgGroups.Select(o => $"o eq '{Escape(o)}'"));
            filters.Add($"(accessScope eq 'ORG' and allowedOrgGroups/any(o: ({org})))");
        }

        // MIXED
        var mixedConditions = new List<string>();

        if (user.PublicGroups?.Any() == true)
        {
            var grp = string.Join(" or ",
                user.PublicGroups.Select(g => $"g eq '{Escape(g)}'"));
            mixedConditions.Add($"allowedPublicGroups/any(g: ({grp}))");
        }

        if (user.Positions?.Any() == true)
        {
            var pos = string.Join(" or ",
                user.Positions.Select(p => $"p eq '{Escape(p)}'"));
            mixedConditions.Add($"allowedPositions/any(p: ({pos}))");
        }

        if (user.OrgGroups?.Any() == true)
        {
            var org = string.Join(" or ",
                user.OrgGroups.Select(o => $"o eq '{Escape(o)}'"));
            mixedConditions.Add($"allowedOrgGroups/any(o: ({org}))");
        }

        if (mixedConditions.Any())
        {
            filters.Add($"(accessScope eq 'MIXED' and ({string.Join(" or ", mixedConditions)}))");
        }

        return "(" + string.Join(" or ", filters) + ")";
    }
    private string Escape(string value)
    {
        return value.Replace("'", "''");
    }

private static Dictionary<string, string> BuildDictionary(string csv)
{
    var dict = new Dictionary<string, string>();

    using var reader = new StringReader(csv);
    string? line;
    bool header = true;

    while ((line = reader.ReadLine()) != null)
    {
        if (header) { header = false; continue; }

        var cols = line.Split(new[] { ',' }, 2);

        if (cols.Length < 2)
            continue;

        var term = cols[0]?.Trim();
        var synonyms = cols[1]?.Trim();

        if (string.IsNullOrEmpty(term) || string.IsNullOrEmpty(synonyms))
            continue;

        synonyms = synonyms.Trim('"');

        foreach (var s in synonyms.Split('|'))
        {
            var key = s.Trim();
            if (!string.IsNullOrEmpty(key) && !dict.ContainsKey(key))
            {
                dict[key] = term;
            }
        }

    }
    // ✅ 確認ログ
    Console.WriteLine($"DICT COUNT = {dict.Count}");
    return dict;
}

private static Dictionary<string, string> BuildOrgDictionary(string csv)
{
    var dict = new Dictionary<string, string>();

    using var reader = new StringReader(csv);
    string? line;
    bool header = true;

    while ((line = reader.ReadLine()) != null)
    {
        if (header) { header = false; continue; }

        var cols = line.Split(',');

        if (cols.Length < 3) continue;

        var orgName = cols[1];
        var synonym = cols[2];

        if (!string.IsNullOrEmpty(synonym))
        {
            var key = synonym.Trim();
            if (!dict.ContainsKey(key))
                dict[key] = orgName;
        }
    }

    return dict;
}

private async Task<string> GetCsv(string path)
{
    var GRAPH = "https://graph.microsoft.com/v1.0";

    var tenantId = Environment.GetEnvironmentVariable("TENANT_ID");
    var clientId = Environment.GetEnvironmentVariable("CLIENT_ID");
    var clientSecret = Environment.GetEnvironmentVariable("CLIENT_SECRET");

    // トークン取得
    var tokenUrl = $"https://login.microsoftonline.com/{tenantId}/oauth2/v2.0/token";

    var tokenRes = await http.PostAsync(tokenUrl, new FormUrlEncodedContent(
        new Dictionary<string, string>
        {
            {"grant_type", "client_credentials"},
            {"client_id", clientId},
            {"client_secret", clientSecret},
            {"scope", "https://graph.microsoft.com/.default"}
        }
    ));

    var tokenJson = await tokenRes.Content.ReadAsStringAsync();
    var tokenData = JsonDocument.Parse(tokenJson);
    var accessToken = tokenData.RootElement.GetProperty("access_token").GetString();

    var encodedPath = path.Replace(" ", "%20");

    var url = $"{GRAPH}/sites/{siteId}/drives/{driveId}/root:/{encodedPath}:/content";

    Console.WriteLine($"GET CSV PATH = {path}");
    Console.WriteLine($"URL = {url}");

    var req = new HttpRequestMessage(HttpMethod.Get, url);
    req.Headers.Add("Authorization", $"Bearer {accessToken}");

    var res = await http.SendAsync(req);

    if (!res.IsSuccessStatusCode)
    {
        throw new Exception($"CSV取得失敗: {res.StatusCode}");
    }

    return await res.Content.ReadAsStringAsync();
}

private static string ExpandQuery(string message, Dictionary<string, string> dict)
{
    var results = new HashSet<string>();

    foreach (var kv in dict.OrderByDescending(x => x.Key.Length))
    {
        if (message.Contains(kv.Key))
        {
            // ✅ デバッグログ（ここに入れる）
            Console.WriteLine($"HIT: {kv.Key} => {kv.Value}");

            results.Add(kv.Value); // 正規語
            results.Add(kv.Key);   // 元語
        }
    }

    // 元文も必ず入れる
    results.Add(message);

    if (results.Count > 1)
    {
        return string.Join(" OR ", results);
    }

    return message;
}

private static string NormalizeMessage(
    string message,
    Dictionary<string, string> dict,
    Dictionary<string, string> orgDict)
{
    string normalized = message;

    // 全角スペース → 半角
    normalized = normalized.Replace("　", " ");
    normalized = normalized.Trim();

    foreach (var kv in dict.OrderByDescending(x => x.Key.Length))
    {
        if (normalized.Contains(kv.Key))
        {
            Console.WriteLine($"REPLACE: {kv.Key} => {kv.Value}");
            normalized = normalized.Replace(kv.Key, kv.Value);
        }
    }

    return normalized;
}

}

public class UserInfo
{
    public string UserCode { get; set; }
    public List<string> PublicGroups { get; set; }
    public List<string> Positions { get; set; }
    public List<string> OrgGroups { get; set; }
}