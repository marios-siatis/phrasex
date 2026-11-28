using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace PhraseX.Serverless.Data;

public record StoredCategory(int Id, string Name);
public record CategoryPage(IReadOnlyList<StoredCategory> Items, Dictionary<string, AttributeValue>? NextKey);

/// <summary>Category catalogue. IDs are preserved from the PostgreSQL source.</summary>
public sealed class CategoryRepository(IAmazonDynamoDB db, string tableName)
{
    private static AttributeValue S(string value) => new() { S = value };
    private static string SortKey(int id) => $"CATEGORY#{id:D10}";

    public async Task CreateAsync(StoredCategory category, CancellationToken ct = default)
    {
        if (category.Id <= 0 || string.IsNullOrWhiteSpace(category.Name)) throw new ArgumentException("A positive category ID and name are required.");
        await db.PutItemAsync(new PutItemRequest
        {
            TableName = tableName, ConditionExpression = "attribute_not_exists(pk)",
            Item = new() { ["pk"] = S("CATEGORIES"), ["sk"] = S(SortKey(category.Id)), ["name"] = S(category.Name) }
        }, ct);
    }

    public async Task<CategoryPage> ListAsync(int limit, Dictionary<string, AttributeValue>? cursor = null, CancellationToken ct = default)
    {
        var response = await db.QueryAsync(new QueryRequest
        {
            TableName = tableName, ConsistentRead = true, Limit = Math.Clamp(limit, 1, 100), ExclusiveStartKey = cursor,
            KeyConditionExpression = "pk = :pk AND begins_with(sk, :prefix)",
            ExpressionAttributeValues = new() { [":pk"] = S("CATEGORIES"), [":prefix"] = S("CATEGORY#") }
        }, ct);
        var items = response.Items.Select(item => new StoredCategory(int.Parse(item["sk"].S["CATEGORY#".Length..], System.Globalization.CultureInfo.InvariantCulture), item["name"].S)).ToList();
        return new(items, response.LastEvaluatedKey is { Count: > 0 } ? response.LastEvaluatedKey : null);
    }

    // Call this before persisting user preferences. The legacy API ignores
    // unknown IDs; this returns only existing IDs, in input order.
    public async Task<IReadOnlyList<int>> FilterExistingAsync(IEnumerable<int> ids, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var requested = ids.Distinct().ToArray();
        if (requested.Length > 100) throw new ArgumentOutOfRangeException(nameof(ids), "At most 100 categories may be selected.");
        var found = new List<int>();
        foreach (var id in requested)
        {
            if (id <= 0) continue;
            var result = await db.GetItemAsync(new GetItemRequest
            {
                TableName = tableName, ConsistentRead = true,
                Key = new() { ["pk"] = S("CATEGORIES"), ["sk"] = S(SortKey(id)) }
            }, ct);
            if (result.Item is { Count: > 0 }) found.Add(id);
        }
        return found;
    }
}
