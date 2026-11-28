using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace PhraseX.Serverless.Data;

/// <summary>Conditional claim operations for scheduled posts. Not wired to production.</summary>
public sealed class PostClaims(IAmazonDynamoDB db, string tableName)
{
    private static AttributeValue S(string value) => new() { S = value };
    private static AttributeValue N(long value) => new() { N = value.ToString(System.Globalization.CultureInfo.InvariantCulture) };

    public async Task<bool> TryClaimAsync(string postId, long version, string claimId, DateTimeOffset now, TimeSpan lease, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(postId) || string.IsNullOrWhiteSpace(claimId)) throw new ArgumentException("Post and claim IDs are required.");
        if (version < 0 || lease <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(lease));
        try
        {
            await db.UpdateItemAsync(new UpdateItemRequest
            {
                TableName = tableName,
                Key = new() { ["pk"] = S($"POST#{postId}"), ["sk"] = S("META") },
                ConditionExpression = "#status = :pending AND #version = :version AND scheduledAtEpoch <= :now",
                UpdateExpression = "SET #status = :claimed, claimId = :claimId, leaseUntilEpoch = :leaseUntil",
                ExpressionAttributeNames = new() { ["#status"] = "status", ["#version"] = "version" },
                ExpressionAttributeValues = new()
                {
                    [":pending"] = S("pending"), [":claimed"] = S("claimed"), [":version"] = N(version),
                    [":now"] = N(now.ToUnixTimeMilliseconds()), [":leaseUntil"] = N(now.Add(lease).ToUnixTimeMilliseconds()), [":claimId"] = S(claimId)
                }
            }, ct);
            return true;
        }
        catch (ConditionalCheckFailedException) { return false; }
    }

    public async Task<bool> MarkForReconciliationAsync(string postId, string claimId, DateTimeOffset now, CancellationToken ct = default)
    {
        try
        {
            await db.UpdateItemAsync(new UpdateItemRequest
            {
                TableName = tableName,
                Key = new() { ["pk"] = S($"POST#{postId}"), ["sk"] = S("META") },
                ConditionExpression = "#status IN (:claimed, :containerCreated) AND claimId = :claimId AND leaseUntilEpoch <= :now",
                UpdateExpression = "SET #status = :reconcile",
                ExpressionAttributeNames = new() { ["#status"] = "status" },
                ExpressionAttributeValues = new() { [":claimed"] = S("claimed"), [":containerCreated"] = S("container_created"), [":claimId"] = S(claimId), [":now"] = N(now.ToUnixTimeMilliseconds()), [":reconcile"] = S("needs_reconciliation") }
            }, ct);
            return true;
        }
        catch (ConditionalCheckFailedException) { return false; }
    }

    // Persist the external identifier before attempting publication. A response
    // lost before this write remains ambiguous and must be reconciled manually.
    public Task<bool> RecordContainerAsync(string postId, string claimId, string containerId, CancellationToken ct = default) =>
        TransitionAsync(postId, claimId, "claimed", "container_created", "containerId", containerId, ct);

    public Task<bool> RecordPublicationAsync(string postId, string claimId, string mediaId, CancellationToken ct = default) =>
        TransitionAsync(postId, claimId, "container_created", "published", "mediaId", mediaId, ct);

    private async Task<bool> TransitionAsync(string postId, string claimId, string from, string to, string attribute, string value, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(postId) || string.IsNullOrWhiteSpace(claimId) || string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Post, claim and external IDs are required.");
        try
        {
            await db.UpdateItemAsync(new UpdateItemRequest
            {
                TableName = tableName,
                Key = new() { ["pk"] = S($"POST#{postId}"), ["sk"] = S("META") },
                ConditionExpression = "#status = :from AND claimId = :claimId",
                UpdateExpression = "SET #status = :to, #externalId = :value",
                ExpressionAttributeNames = new() { ["#status"] = "status", ["#externalId"] = attribute },
                ExpressionAttributeValues = new() { [":from"] = S(from), [":to"] = S(to), [":claimId"] = S(claimId), [":value"] = S(value) }
            }, ct);
            return true;
        }
        catch (ConditionalCheckFailedException) { return false; }
    }
}
