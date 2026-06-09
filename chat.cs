using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;

public class Chat
{
    private static readonly HttpClient http = new HttpClient();

    [Function("chat")]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", "options")] HttpRequestData req)
    {
        var response = req.CreateResponse(HttpStatusCode.OK);

        // ✅ CORS
        response.Headers.Add("Access-Control-Allow-Origin", "*");
        response.Headers.Add("Access-Control-Allow-Methods", "GET,POST,OPTIONS");
        response.Headers.Add("Access-Control-Allow-Headers", "Content-Type");

        if (req.Method == "OPTIONS")
            return response;

        // =========================
        // ① 入力受け取り
        // =========================
        var body = await new StreamReader(req.Body).ReadToEndAsync();
        var input = JsonSerializer.Deserialize<JsonElement>(body);
        var message = input.GetProperty("message").GetString();

        // =========================
        // ② AI Search
        // =========================
        var searchUrl = "https://chatbot-ai-search2.search.windows.net/indexes/chatbot-index/docs/search?api-version=2021-04-30-Preview";

        var searchBody = new
        {
            search = message,
            top = 5
        };

        var searchReq = new HttpRequestMessage(HttpMethod.Post, searchUrl);
        searchReq.Headers.Add("api-key", Environment.GetEnvironmentVariable("SEARCH_KEY"));
        searchReq.Content = new StringContent(
            JsonSerializer.Serialize(searchBody),
            Encoding.UTF8,
            "application/json"
        );

        var searchRes = await http.SendAsync(searchReq);
        var searchJson = await searchRes.Content.ReadAsStringAsync();

        var searchData = JsonSerializer.Deserialize<JsonElement>(searchJson);

        // ✅ 検索結果テキスト結合
        var contents = "";
        var sources = new List<object>();

        if (searchData.TryGetProperty("value", out var results))
        {
            foreach (var doc in results.EnumerateArray())
            {

                var contentText = doc.GetProperty("content").GetString();
                contents += contentText + "\n";

                sources.Add(new {
                    title = doc.GetProperty("title").GetString(),
                    link = doc.GetProperty("link").GetString(),
                    sourceType = doc.GetProperty("sourceType").GetString(),
                    lastModified = doc.GetProperty("lastModified").GetString()
                });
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
以下の情報を使って質問に答えてください。
わからない場合は「不明」と答えてください。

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


        string answer = "";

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
}