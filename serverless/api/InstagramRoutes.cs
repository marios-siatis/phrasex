using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Microsoft.AspNetCore.WebUtilities;
using PhraseX.Serverless.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;

internal static class InstagramRoutes
{
    internal record AccountInput(string InstagramUserId, string DisplayName, string AccessToken, string? RefreshToken);
    public static void MapInstagram(this WebApplication app, string table)
    {
        var admin = app.MapGroup("/api/admin").RequireCurrentAdmin();
        var config = app.Configuration.GetSection("Instagram");
        admin.MapPost("/instagramaccounts", async (AccountInput account, InstagramAccountRepository accounts, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(account.AccessToken) || string.IsNullOrWhiteSpace(account.DisplayName) ||
                string.IsNullOrWhiteSpace(account.InstagramUserId)) return Results.BadRequest();
            var saved = new InstagramAccountMetadata(RandomNumberGenerator.GetInt32(1,int.MaxValue), account.InstagramUserId.Trim(),
                account.DisplayName.Trim(), DateTimeOffset.UtcNow);
            try { await accounts.CreateAsync(saved, new(account.AccessToken.Trim(), account.RefreshToken?.Trim()), ct); }
            catch (TransactionCanceledException e) when (e.CancellationReasons.Any(r => r.Code == "ConditionalCheckFailed"))
            { return Results.Conflict(new { message = "Instagram account already exists." }); }
            return Results.Created($"/api/admin/instagramaccounts/{saved.Id}", saved);
        });
        admin.MapGet("/instagramaccounts", async (IAmazonDynamoDB db, CancellationToken ct) =>
        {
            List<InstagramAccountMetadata> result = [];
            Dictionary<string,AttributeValue>? cursor = null;
            do
            {
                var page = await db.QueryAsync(new QueryRequest { TableName = table, IndexName = "directory",
                    KeyConditionExpression = "indexPk = :p", ExpressionAttributeValues = new() { [":p"] = new("INSTAGRAM_DIRECTORY") },
                    Limit = 100, ExclusiveStartKey = cursor }, ct);
                foreach (var key in page.Items)
                {
                    var pk = key["pk"].S;
                    var row = (await db.GetItemAsync(table, new Dictionary<string,AttributeValue> {
                        ["pk"] = new(pk), ["sk"] = new("META") }, ct)).Item;
                    if (row.Count > 0) result.Add(new(int.Parse(pk[10..]), row["instagramUserId"].S, row["displayName"].S, DateTimeOffset.Parse(row["createdAt"].S)));
                }
                cursor = page.LastEvaluatedKey;
            } while (cursor?.Count > 0);
            return result;
        });
        admin.MapGet("/instagramauth/url", async (ClaimsPrincipal principal, IAmazonDynamoDB db, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(config["AppId"]) || string.IsNullOrWhiteSpace(config["RedirectUri"])) return Results.BadRequest();
            var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await db.PutItemAsync(table, new() { ["pk"] = new("OAUTH#" + state), ["sk"] = new("STATE"),
                ["owner"] = new(principal.FindFirstValue(ClaimTypes.NameIdentifier)!),
                ["expiresAt"] = new() { N = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds().ToString() } }, ct);
            return Results.Ok(new { url = QueryHelpers.AddQueryString("https://www.instagram.com/oauth/authorize", new Dictionary<string,string?> {
                ["client_id"] = config["AppId"], ["redirect_uri"] = config["RedirectUri"], ["response_type"] = "code",
                ["scope"] = config["Scopes"] ?? "instagram_business_basic,instagram_business_content_publish", ["state"] = state }) });
        });
        app.MapGet("/api/admin/instagramauth/callback", async (string code, string state, IAmazonDynamoDB db,
            UserRepository users, InstagramAccountRepository accounts, IHttpClientFactory clients, CancellationToken ct) =>
        {
            if (state.Length != 64 || string.IsNullOrWhiteSpace(code)) return Results.BadRequest();
            DeleteItemResponse consumed;
            try
            {
                consumed = await db.DeleteItemAsync(new DeleteItemRequest { TableName = table,
                    Key = new() { ["pk"] = new("OAUTH#" + state), ["sk"] = new("STATE") }, ReturnValues = ReturnValue.ALL_OLD,
                    ConditionExpression = "expiresAt > :now", ExpressionAttributeValues = new() { [":now"] = new() { N = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString() } }
                }, ct);
            }
            catch (ConditionalCheckFailedException) { return Results.BadRequest(new { message = "Authorization expired. Start again." }); }
            if ((await users.FindByIdAsync(Guid.Parse(consumed.Attributes["owner"].S), ct))?.IsAdmin != true) return Results.Forbid();
            var client = clients.CreateClient();
            using var response = await client.PostAsync("https://api.instagram.com/oauth/access_token",
                new FormUrlEncodedContent(new Dictionary<string,string> { ["client_id"] = config["AppId"]!, ["client_secret"] = config["AppSecret"]!,
                    ["redirect_uri"] = config["RedirectUri"]!, ["grant_type"] = "authorization_code", ["code"] = code }), ct);
            if (!response.IsSuccessStatusCode) return Results.BadRequest(new { message = "Instagram token exchange failed." });
            using var exchange = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
            var token = exchange.RootElement.GetProperty("access_token").GetString()!;
            using var me = new HttpRequestMessage(HttpMethod.Get, "https://graph.instagram.com/me?fields=id,user_id,username");
            me.Headers.Authorization = new("Bearer",token);
            using var identity = await client.SendAsync(me, ct);
            if (!identity.IsSuccessStatusCode) return Results.BadRequest(new { message = "Instagram account lookup failed." });
            using var account = JsonDocument.Parse(await identity.Content.ReadAsStreamAsync(ct));
            var remoteId = account.RootElement.TryGetProperty("user_id", out var uid) ? uid.ToString() : exchange.RootElement.GetProperty("user_id").ToString();
            var name = account.RootElement.GetProperty("username").GetString() ?? remoteId;
            var link = (await db.GetItemAsync(table, new Dictionary<string,AttributeValue> { ["pk"] = new("INSTAGRAM_USER#" + remoteId), ["sk"] = new("ACCOUNT") }, true, ct)).Item;
            if (link.Count == 0)
                await accounts.CreateAsync(new(RandomNumberGenerator.GetInt32(1,int.MaxValue), remoteId, name, DateTimeOffset.UtcNow), new(token,null), ct);
            else await accounts.ReplaceCredentialsAsync(int.Parse(link["accountId"].N), new(token,null), ct);
            return Results.Content("<h1>Instagram connected</h1><script>setTimeout(()=>window.close(),1200)</script>", "text/html");
        });
    }
}
