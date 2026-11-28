using System.Globalization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace PhraseX.Serverless.Data;

public record NewScheduledPost(int Id, Guid QuoteImageId, int InstagramAccountId, DateTimeOffset ScheduledAt);
public record ScheduleOutboxEntry(string SortKey, int PostId, long Version, string Action, DateTimeOffset ScheduledAt);
public record ScheduleOutboxPage(IReadOnlyList<ScheduleOutboxEntry> Items, Dictionary<string, AttributeValue>? NextKey);

/// <summary>Atomic post and scheduler-intent writes; not yet connected to the API or a worker.</summary>
public sealed class ScheduledPostRepository(IAmazonDynamoDB db, string tableName)
{
    private static AttributeValue S(string value) => new() { S = value };
    private static AttributeValue N(long value) => new() { N = value.ToString(CultureInfo.InvariantCulture) };
    private static string PostKey(int id) => $"POST#{id}";
    private static string OutboxKey(int id, long version) => $"POST#{id:D10}#VERSION#{version:D20}";

    public async Task CreateAsync(NewScheduledPost post, CancellationToken ct = default, int? completedPost = null)
    {
        if (post.Id <= 0 || post.InstagramAccountId <= 0 || post.QuoteImageId == Guid.Empty) throw new ArgumentException("Valid IDs are required.");
        var meta = new Dictionary<string, AttributeValue>
        {
            ["pk"] = S(PostKey(post.Id)), ["sk"] = S("META"), ["version"] = N(1), ["status"] = S("pending"),
            ["quoteImageId"] = S(post.QuoteImageId.ToString("D")), ["instagramAccountId"] = N(post.InstagramAccountId),
            ["scheduledAtEpoch"] = N(post.ScheduledAt.ToUnixTimeMilliseconds())
        };
        meta["createdAt"] = S(DateTimeOffset.UtcNow.ToString("O"));
        meta["indexPk"] = S("POST_DIRECTORY");
        meta["indexSk"] = S(PostKey(post.Id));
        var reservation = new Put { TableName=tableName, Item=new() {
            ["pk"]=S($"ACTIVE#{post.QuoteImageId:D}"),["sk"]=S("POST"),["postId"]=N(post.Id) },
            ConditionExpression = completedPost.HasValue ? "postId = :old" : "attribute_not_exists(pk)" };
        if (completedPost.HasValue) reservation.ExpressionAttributeValues = new() { [":old"]=N(completedPost.Value) };
        await db.TransactWriteItemsAsync(new TransactWriteItemsRequest
        {
            TransactItems = new()
            {
                new() { Put = new Put { TableName = tableName, Item = meta, ConditionExpression = "attribute_not_exists(pk)" } },
                new() { Put = reservation },
                new() { ConditionCheck = Exists($"QUOTE#{post.QuoteImageId:D}") },
                new() { ConditionCheck = Exists($"INSTAGRAM#{post.InstagramAccountId}") },
                Reference($"QUOTE#{post.QuoteImageId:D}",post.Id),
                Reference($"INSTAGRAM#{post.InstagramAccountId}",post.Id),
                OutboxPut(post.Id, 1, "upsert", post.ScheduledAt)
            }
        }, ct);
    }

    private ConditionCheck Exists(string pk) => new() { TableName=tableName,
        Key=new() { ["pk"]=S(pk), ["sk"]=S("META") }, ConditionExpression="attribute_exists(pk) AND attribute_not_exists(deleting)" };

    private TransactWriteItem Reference(string parent, int post) => new() { Put=new Put { TableName=tableName,
        Item=new() { ["pk"]=S(parent), ["sk"]=S(PostKey(post)) } } };

    public async Task RescheduleAsync(int id, long expectedVersion, DateTimeOffset scheduledAt, CancellationToken ct = default, int? account = null)
    {
        if (id <= 0 || expectedVersion <= 0 || expectedVersion == long.MaxValue) throw new ArgumentOutOfRangeException(nameof(expectedVersion));
        var transaction = new TransactWriteItemsRequest
        {
            TransactItems = new()
            {
                new() { Update = new Update
                {
                    TableName = tableName, Key = new() { ["pk"] = S(PostKey(id)), ["sk"] = S("META") },
                    ConditionExpression = "#status = :pending AND #version = :expected",
                    UpdateExpression = "SET #version = :next, scheduledAtEpoch = :scheduled",
                    ExpressionAttributeNames = new() { ["#status"] = "status", ["#version"] = "version" },
                    ExpressionAttributeValues = new() { [":pending"] = S("pending"), [":expected"] = N(expectedVersion), [":next"] = N(expectedVersion + 1), [":scheduled"] = N(scheduledAt.ToUnixTimeMilliseconds()) }
                } },
                OutboxPut(id, expectedVersion + 1, "upsert", scheduledAt)
            }
        };
        if (account.HasValue)
        {
            var update = transaction.TransactItems[0].Update;
            update.UpdateExpression += ", instagramAccountId = :account";
            update.ExpressionAttributeValues[":account"] = N(account.Value);
            transaction.TransactItems.Add(new() { ConditionCheck=Exists($"INSTAGRAM#{account.Value}") });
            transaction.TransactItems.Add(Reference($"INSTAGRAM#{account.Value}",id));
        }
        await db.TransactWriteItemsAsync(transaction,ct);
    }

    public async Task CancelAsync(int id, long expectedVersion, CancellationToken ct = default)
    {
        if (id <= 0 || expectedVersion <= 0) throw new ArgumentOutOfRangeException();
        var version = checked(expectedVersion + 1);
        await db.TransactWriteItemsAsync(new TransactWriteItemsRequest
        {
            TransactItems = new()
            {
                new() { Update = new Update {
                    TableName = tableName, Key = new() { ["pk"] = S(PostKey(id)), ["sk"] = S("META") },
                    ConditionExpression = "#s = :pending AND #v = :old",
                    UpdateExpression = "SET #s = :cancelled, #v = :new",
                    ExpressionAttributeNames = new() { ["#s"] = "status", ["#v"] = "version" },
                    ExpressionAttributeValues = new() { [":pending"] = S("pending"), [":cancelled"] = S("cancelled"), [":old"] = N(expectedVersion), [":new"] = N(version) }
                } },
                OutboxPut(id, version, "cancel", DateTimeOffset.UnixEpoch)
            }
        }, ct);
    }

    public async Task<ScheduleOutboxPage> ListOutboxAsync(int limit, Dictionary<string, AttributeValue>? cursor = null, CancellationToken ct = default)
    {
        var response = await db.QueryAsync(new QueryRequest
        {
            TableName = tableName, ConsistentRead = true, Limit = Math.Clamp(limit, 1, 100), ExclusiveStartKey = cursor,
            KeyConditionExpression = "pk = :pk", ExpressionAttributeValues = new() { [":pk"] = S("OUTBOX#SCHEDULE") }
        }, ct);
        return new(response.Items.Select(x => new ScheduleOutboxEntry(x["sk"].S, int.Parse(x["postId"].N, CultureInfo.InvariantCulture),
            long.Parse(x["version"].N, CultureInfo.InvariantCulture), x["action"].S,
            DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(x["scheduledAtEpoch"].N, CultureInfo.InvariantCulture)))).ToList(),
            response.LastEvaluatedKey is { Count: > 0 } ? response.LastEvaluatedKey : null);
    }

    private TransactWriteItem OutboxPut(int id, long version, string action, DateTimeOffset at) => new()
    {
        Put = new Put
        {
            TableName = tableName, ConditionExpression = "attribute_not_exists(pk)",
            Item = new() { ["pk"] = S("OUTBOX#SCHEDULE"), ["sk"] = S(OutboxKey(id, version)), ["postId"] = N(id), ["version"] = N(version), ["action"] = S(action), ["scheduledAtEpoch"] = N(at.ToUnixTimeMilliseconds()) }
        }
    };
}
