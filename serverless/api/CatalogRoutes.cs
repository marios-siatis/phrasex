using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using System.Text;

internal static class CatalogRoutes
{
    public static void MapCatalog(this WebApplication app, string table)
    {
        app.MapGet("/api/quotes", async (string? q, IAmazonDynamoDB db, CancellationToken ct) =>
        {
            var term = q?.Trim().ToLowerInvariant() ?? "";
            var prefix = string.Concat(term.EnumerateRunes().Take(3));
            var partition = term.Length == 0 ? "CATALOG#ALL" : "CATALOG#GRAM#" + prefix;
            List<object> result = [];
            Dictionary<string, AttributeValue>? cursor = null;
            do
            {
                var page = await db.QueryAsync(new QueryRequest {
                    TableName = table, KeyConditionExpression = "pk = :p",
                    ExpressionAttributeValues = new() { [":p"] = new(partition) },
                    ScanIndexForward = false, Limit = 30, ExclusiveStartKey = cursor
                }, ct);
                foreach (var index in page.Items)
                {
                    var id = index["quoteId"].S;
                    var quote = await Get("QUOTE#" + id, "META");
                    if (quote.Count == 0 || quote.ContainsKey("deleting")) continue;
                    var text = quote["quote"].S;
                    var author = quote["author"].S;
                    var category = quote["category"].S;
                    if (!(text.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                          author.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                          category.Contains(term, StringComparison.OrdinalIgnoreCase))) continue;
                    var user = await Get("USER#" + quote["createdById"].S, "PROFILE", "displayName");
                    List<string> tags = [];
                    Dictionary<string, AttributeValue>? tagCursor = null;
                    do
                    {
                        var links = await db.QueryAsync(new QueryRequest {
                            TableName = table, KeyConditionExpression = "pk = :p AND begins_with(sk, :s)",
                            ExpressionAttributeValues = new() { [":p"] = new("QUOTE#" + id), [":s"] = new("TAG#") },
                            ExclusiveStartKey = tagCursor, Limit = 100
                        }, ct);
                        foreach (var link in links.Items)
                        {
                            var tag = await Get("TAGS", link["sk"].S[4..]);
                            if (tag.TryGetValue("name", out var name)) tags.Add(name.S);
                        }
                        tagCursor = links.LastEvaluatedKey;
                    } while (tagCursor?.Count > 0);
                    result.Add(new { id, quote = text, author, category, finalImageUrl = quote["finalImageUrl"].S,
                        attribution = quote.GetValueOrDefault("attribution")?.S, tags,
                        creator = user.GetValueOrDefault("displayName")?.S ?? "Unknown" });
                    if (result.Count == 30) break;
                }
                cursor = page.LastEvaluatedKey;
            } while (cursor?.Count > 0 && result.Count < 30);
            return result;

            async Task<Dictionary<string, AttributeValue>> Get(string pk, string sk, string? projection = null)
            {
                var request = new GetItemRequest { TableName = table,
                    Key = new() { ["pk"] = new(pk), ["sk"] = new(sk) }, ProjectionExpression = projection };
                return (await db.GetItemAsync(request, ct)).Item;
            }
        });
    }
}
