using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace PhraseX.Serverless.Data;

public record StoredCollection(Guid Id, Guid OwnerId, string Name, DateTimeOffset CreatedAt);
public record CollectionPage(IReadOnlyList<StoredCollection> Items, Dictionary<string, AttributeValue>? NextKey);

/// <summary>Owner-scoped collection records and memberships.</summary>
public sealed class CollectionRepository(IAmazonDynamoDB db, string tableName)
{
    private static AttributeValue S(string value) => new() { S = value };
    private static string OwnerKey(Guid owner) => $"USER#{owner:D}";
    private static string CollectionKey(Guid id) => $"COLLECTION#{id:D}";
    private static string MembershipKey(Guid owner, Guid collection) => $"USER#{owner:D}#COLLECTION#{collection:D}";

    public async Task CreateAsync(StoredCollection collection, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(collection.Name)) throw new ArgumentException("Collection name is required.");
        await db.PutItemAsync(new PutItemRequest
        {
            TableName = tableName,
            Item = new()
            {
                ["pk"] = S(OwnerKey(collection.OwnerId)), ["sk"] = S(CollectionKey(collection.Id)),
                ["name"] = S(collection.Name.Trim()), ["createdAt"] = S(collection.CreatedAt.ToUniversalTime().ToString("O"))
            },
            ConditionExpression = "attribute_not_exists(pk)"
        }, ct);
    }

    public async Task<CollectionPage> ListAsync(Guid owner, int limit, Dictionary<string, AttributeValue>? cursor = null, CancellationToken ct = default)
    {
        var response = await db.QueryAsync(new QueryRequest
        {
            TableName = tableName, KeyConditionExpression = "pk = :pk AND begins_with(sk, :prefix)",
            ExpressionAttributeValues = new() { [":pk"] = S(OwnerKey(owner)), [":prefix"] = S("COLLECTION#") },
            Limit = Math.Clamp(limit, 1, 100), ExclusiveStartKey = cursor, ConsistentRead = true
        }, ct);
        var items = response.Items.Where(item => !item.ContainsKey("deleting")).Select(item => new StoredCollection(
            Guid.Parse(item["sk"].S["COLLECTION#".Length..]), owner, item["name"].S,
            DateTimeOffset.Parse(item["createdAt"].S, System.Globalization.CultureInfo.InvariantCulture))).ToList();
        return new(items, response.LastEvaluatedKey is { Count: > 0 } ? response.LastEvaluatedKey : null);
    }

    public async Task AddImageAsync(Guid owner, Guid collectionId, Guid quoteId, CancellationToken ct = default)
    {
        // Check ownership and write the membership atomically; no caller-supplied
        // owner may bypass the API's authenticated owner check.
        await db.TransactWriteItemsAsync(new TransactWriteItemsRequest
        {
            TransactItems = new()
            {
                new() { ConditionCheck = new ConditionCheck
                {
                    TableName = tableName, Key = new() { ["pk"] = S(OwnerKey(owner)), ["sk"] = S(CollectionKey(collectionId)) },
                    ConditionExpression = "attribute_exists(pk) AND attribute_not_exists(deleting)"
                } },
                new() { ConditionCheck = new ConditionCheck
                {
                    TableName = tableName, Key = new() { ["pk"] = S($"QUOTE#{quoteId:D}"), ["sk"] = S("META") },
                    ConditionExpression = "attribute_exists(pk) AND attribute_not_exists(deleting)"
                } },
                new() { Put = new Put
                {
                    TableName = tableName, Item = new() { ["pk"] = S(MembershipKey(owner, collectionId)), ["sk"] = S($"IMAGE#{quoteId:D}"),
                        ["indexPk"] = S($"MEMBERSHIPS#{quoteId:D}"), ["indexSk"] = S(MembershipKey(owner,collectionId)) },
                } }
            }
        }, ct);
    }

    public async Task<(IReadOnlyList<Guid> Items, Dictionary<string, AttributeValue>? NextKey)> ListImagesAsync(
        Guid owner, Guid collectionId, int limit, Dictionary<string, AttributeValue>? cursor = null, CancellationToken ct = default)
    {
        // Membership partitions include the authenticated owner's ID. Confirm
        // the collection exists first so deleted collections are not exposed.
        var collection = await db.GetItemAsync(new GetItemRequest
        {
            TableName = tableName, ConsistentRead = true,
            Key = new() { ["pk"] = S(OwnerKey(owner)), ["sk"] = S(CollectionKey(collectionId)) }
        }, ct);
        if (collection.Item is not { Count: > 0 }) throw new KeyNotFoundException("Collection not found.");
        var result = await db.QueryAsync(new QueryRequest
        {
            TableName = tableName, ConsistentRead = true,
            KeyConditionExpression = "pk = :pk AND begins_with(sk, :prefix)",
            ExpressionAttributeValues = new() { [":pk"] = S(MembershipKey(owner, collectionId)), [":prefix"] = S("IMAGE#") },
            ExclusiveStartKey = cursor, Limit = Math.Clamp(limit, 1, 100)
        }, ct);
        return (result.Items.Select(item => Guid.Parse(item["sk"].S["IMAGE#".Length..])).ToList(),
            result.LastEvaluatedKey is { Count: > 0 } ? result.LastEvaluatedKey : null);
    }

    public async Task RemoveImageAsync(Guid owner, Guid collectionId, Guid quoteId, CancellationToken ct = default)
    {
        await db.TransactWriteItemsAsync(new TransactWriteItemsRequest
        {
            TransactItems = new()
            {
                new() { ConditionCheck = new ConditionCheck
                {
                    TableName = tableName, Key = new() { ["pk"] = S(OwnerKey(owner)), ["sk"] = S(CollectionKey(collectionId)) },
                    ConditionExpression = "attribute_exists(pk)"
                } },
                new() { Delete = new Delete
                {
                    TableName = tableName, Key = new() { ["pk"] = S(MembershipKey(owner, collectionId)), ["sk"] = S($"IMAGE#{quoteId:D}") },
                    ConditionExpression = "attribute_exists(pk)"
                } }
            }
        }, ct);
    }

    public async Task DeleteAsync(Guid owner, Guid id, CancellationToken ct)
    {
        var key = new Dictionary<string, AttributeValue> { ["pk"] = S(OwnerKey(owner)), ["sk"] = S(CollectionKey(id)) };
        await db.UpdateItemAsync(new UpdateItemRequest {
            TableName = tableName, Key = key, ConditionExpression = "attribute_exists(pk)",
            UpdateExpression = "SET deleting = :yes", ExpressionAttributeValues = new() { [":yes"] = new() { BOOL = true } }
        }, ct);
        while (true)
        {
            var page = await ListImagesAsync(owner, id, 100, null, ct);
            if (page.Items.Count == 0) break;
            foreach (var image in page.Items)
                await db.DeleteItemAsync(tableName, new Dictionary<string, AttributeValue> {
                    ["pk"] = S(MembershipKey(owner,id)), ["sk"] = S($"IMAGE#{image:D}")
                }, ct);
        }
        await db.DeleteItemAsync(tableName, key, ct);
    }
}
