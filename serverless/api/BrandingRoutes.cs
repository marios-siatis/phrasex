using System.Security.Claims;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using PhraseX.Serverless.Data;
using Microsoft.Extensions.FileProviders;

internal record Branding(string Title, string Description, string LogoName);

internal static class BrandingRoutes
{
    public static void MapBranding(this WebApplication app, string table)
    {
        var logos = Path.Combine(app.Environment.ContentRootPath, "logos");
        if (Directory.Exists(logos))
            app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(logos), RequestPath = "/logos" });
        app.MapGet("/api/logos", () => Directory.Exists(logos)
            ? Directory.GetFiles(logos).Select(Path.GetFileName).ToArray() : []);

        async Task<Dictionary<string, AttributeValue>?> FirstAsync(IAmazonDynamoDB db, CancellationToken ct)
        {
            var result = await db.QueryAsync(new QueryRequest {
                TableName = table, Limit = 1, ConsistentRead = true, KeyConditionExpression = "pk = :key",
                ExpressionAttributeValues = new() { [":key"] = new("SITEBRANDINGS") }
            }, ct);
            return result.Items.FirstOrDefault();
        }
        app.MapGet("/api/branding", async (IAmazonDynamoDB db, CancellationToken ct) =>
        {
            var item = await FirstAsync(db, ct);
            return item == null ? new Branding("PhraseX", "Be good, even unseen.", "phrasex.jpg")
                : new Branding(item["title"].S, item["description"].S, item["logoname"].S);
        });
        app.MapPut("/api/branding", async (Branding edit, ClaimsPrincipal principal, UserRepository users, IAmazonDynamoDB db, CancellationToken ct) =>
        {
            if (!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id)) return Results.Unauthorized();
            if ((await users.FindByIdAsync(id, ct))?.IsAdmin != true) return Results.Forbid();
            if (string.IsNullOrWhiteSpace(edit.Title) || string.IsNullOrWhiteSpace(edit.Description) || string.IsNullOrWhiteSpace(edit.LogoName))
                return Results.BadRequest(new { message = "Title, description and logo are required." });
            var saved = new Branding(edit.Title.Trim(), edit.Description.Trim(), edit.LogoName.Trim());
            var current = await FirstAsync(db, ct);
            await db.PutItemAsync(table, new() {
                ["pk"] = new("SITEBRANDINGS"), ["sk"] = current?["sk"] ?? new("DEFAULT"),
                ["title"] = new(saved.Title), ["description"] = new(saved.Description), ["logoname"] = new(saved.LogoName)
            }, ct);
            return Results.Ok(saved);
        }).RequireAuthorization();
    }
}
