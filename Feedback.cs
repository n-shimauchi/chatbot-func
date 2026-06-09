using System.Net;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using System.Data.SqlClient;
using Microsoft.Data.SqlClient;
public class Feedback
{
    [Function("feedback")]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post")] HttpRequestData req)
    {
        var response = req.CreateResponse(HttpStatusCode.OK);

        // CORS（必要なら）
        response.Headers.Add("Access-Control-Allow-Origin", "*");

        try
        {
            var body = await new StreamReader(req.Body).ReadToEndAsync();
            var data = JsonSerializer.Deserialize<JsonElement>(body);

            var question = data.GetProperty("question").GetString();
            var answer = data.GetProperty("answer").GetString();
            var rating = data.GetProperty("rating").GetString();
            var comment = data.GetProperty("comment").GetString();
            var userId = data.GetProperty("userId").GetString();

            var connStr = Environment.GetEnvironmentVariable("SQL_CONNECTION_STRING");

            using (SqlConnection conn = new SqlConnection(connStr))
            {
                await conn.OpenAsync();

                var cmd = new SqlCommand(@"
                    INSERT INTO chatbot_feedback
                    (question, answer, rating, comment, user_id)
                    VALUES (@q, @a, @r, @c, @u)
                ", conn);

                cmd.Parameters.AddWithValue("@q", question ?? "");
                cmd.Parameters.AddWithValue("@a", answer ?? "");
                cmd.Parameters.AddWithValue("@r", rating ?? "");
                cmd.Parameters.AddWithValue("@c", comment ?? "");
                cmd.Parameters.AddWithValue("@u", userId ?? "");

                await cmd.ExecuteNonQueryAsync();
            }

            await response.WriteStringAsync("{\"status\":\"saved\"}");
        }
        catch (Exception ex)
        {
            await response.WriteStringAsync("{\"error\":\"save error\"}");
        }

        return response;
    }
}