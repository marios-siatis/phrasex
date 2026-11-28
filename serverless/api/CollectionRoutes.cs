using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using PhraseX.Serverless.Data;
using System.Security.Claims;

internal static class CollectionRoutes
{
    internal record Create(string Name);
    internal record Member(Guid QuoteImageId);
    internal record Summary(Guid Id, string Name, DateTimeOffset CreatedAt, int ItemCount);

    public static void MapCollections(this WebApplication app, string table)
    {
        var group = app.MapGroup("/api/collections").RequireAuthorization();
        group.AddEndpointFilter(async (context, next) =>
        {
            var principal = context.HttpContext.User;
            var users = context.HttpContext.RequestServices.GetRequiredService<UserRepository>();
            if (!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var owner) ||
                await users.FindByIdAsync(owner, context.HttpContext.RequestAborted) is null) return Results.Unauthorized();
            try { return await next(context); }
            catch (ConditionalCheckFailedException) { return Results.NotFound(); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (TransactionCanceledException e) when (e.CancellationReasons.Any(r => r.Code == "ConditionalCheckFailed"))
            { return Results.NotFound(); }
        });
        static Guid Owner(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
        static async Task<List<Guid>> Members(CollectionRepository repo, Guid owner, Guid id, CancellationToken ct)
        {
            List<Guid> images = [];
            Dictionary<string, AttributeValue>? cursor = null;
            do
            {
                var page = await repo.ListImagesAsync(owner, id, 100, cursor, ct);
                images.AddRange(page.Items);
                cursor = page.NextKey;
            } while (cursor != null);
            return images;
        }
        group.MapGet("", async (ClaimsPrincipal user, CollectionRepository repo, CancellationToken ct) =>
        {
            var owner = Owner(user);
            List<Summary> all = [];
            Dictionary<string, AttributeValue>? cursor = null;
            do
            {
                var page = await repo.ListAsync(owner, 100, cursor, ct);
                foreach (var c in page.Items)
                    all.Add(new(c.Id, c.Name, c.CreatedAt, (await Members(repo, owner, c.Id, ct)).Count));
                cursor = page.NextKey;
            } while (cursor != null);
            return all.OrderByDescending(c => c.CreatedAt);
        });
        group.MapPost("", async (ClaimsPrincipal user, Create data, CollectionRepository repo, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(data.Name)) return Results.BadRequest(new { message = "Collection name is required." });
            var c = new StoredCollection(Guid.NewGuid(), Owner(user), data.Name.Trim(), DateTimeOffset.UtcNow);
            await repo.CreateAsync(c, ct);
            return Results.Created($"/api/collections/{c.Id}", new Summary(c.Id, c.Name, c.CreatedAt, 0));
        });
        group.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal user, IAmazonDynamoDB db, CollectionRepository repo, CancellationToken ct) =>
        {
            var owner = Owner(user);
            var parent = (await db.GetItemAsync(table, new Dictionary<string,AttributeValue> {
                ["pk"] = new($"USER#{owner:D}"), ["sk"] = new($"COLLECTION#{id:D}")
            }, true, ct)).Item;
            if (parent.Count == 0 || parent.ContainsKey("deleting")) return Results.NotFound();
            List<(DateTimeOffset Time,object Value)> quotes = [];
            foreach (var image in await Members(repo, owner, id, ct))
            {
                var q = (await db.GetItemAsync(table, new Dictionary<string,AttributeValue> {
                    ["pk"] = new($"QUOTE#{image:D}"), ["sk"] = new("META")
                }, ct)).Item;
                if (q.Count > 0) quotes.Add((DateTimeOffset.Parse(q["createdAt"].S), new { id = image,
                    quote = q["quote"].S, author = q["author"].S, category = q["category"].S, finalImageUrl = q["finalImageUrl"].S }));
            }
            return Results.Ok(new { collection = new Summary(id, parent["name"].S, DateTimeOffset.Parse(parent["createdAt"].S), quotes.Count),
                items = quotes.OrderByDescending(q => q.Time).Select(q => q.Value) });
        });
        group.MapDelete("/{id:guid}", async (Guid id, ClaimsPrincipal user, CollectionRepository repo, CancellationToken ct) =>
        { await repo.DeleteAsync(Owner(user), id, ct); return Results.NoContent(); });
        group.MapPost("/{id:guid}/items", async (Guid id, Member member, ClaimsPrincipal user, CollectionRepository repo, CancellationToken ct) =>
        { await repo.AddImageAsync(Owner(user), id, member.QuoteImageId, ct); return Results.NoContent(); });
        group.MapDelete("/{id:guid}/items/{image:guid}", async (Guid id, Guid image, ClaimsPrincipal user, CollectionRepository repo, CancellationToken ct) =>
        { await repo.RemoveImageAsync(Owner(user), id, image, ct); return Results.NoContent(); });
    }
}
