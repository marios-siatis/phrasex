using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace PhraseX.Serverless.Data;

public record InstagramAccountMetadata(int Id, string InstagramUserId, string DisplayName, DateTimeOffset CreatedAt);
public record InstagramCredentials(string AccessToken, string? RefreshToken);

/// <summary>Stores metadata separately from encrypted credentials and enforces Instagram ID uniqueness.</summary>
public sealed class InstagramAccountRepository(IAmazonDynamoDB db, string tableName, TokenProtector protector)
{
    private static AttributeValue S(string value) => new() { S = value };
    private static AttributeValue B(byte[] value) => new() { B = new MemoryStream(value, writable: false) };
    private static string AccountKey(int id) => $"INSTAGRAM#{id}";

    public async Task CreateAsync(InstagramAccountMetadata account, InstagramCredentials credentials, CancellationToken ct = default)
    {
        if (account.Id <= 0 || string.IsNullOrWhiteSpace(account.InstagramUserId)) throw new ArgumentException("A valid account ID and Instagram user ID are required.");
        var context = account.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var access = await protector.EncryptAsync(context, credentials.AccessToken, ct);
        var refresh = string.IsNullOrWhiteSpace(credentials.RefreshToken) ? null : await protector.EncryptAsync(context, credentials.RefreshToken, ct);
        var secret = new Dictionary<string, AttributeValue> { ["pk"] = S(AccountKey(account.Id)), ["sk"] = S("CREDENTIALS"), ["accessToken"] = B(access) };
        if (refresh is not null) secret["refreshToken"] = B(refresh);
        var metadata = new Dictionary<string, AttributeValue>
        {
            ["pk"] = S(AccountKey(account.Id)), ["sk"] = S("META"), ["instagramUserId"] = S(account.InstagramUserId),
            ["displayName"] = S(account.DisplayName), ["createdAt"] = S(account.CreatedAt.ToUniversalTime().ToString("O"))
        };
        metadata["indexPk"] = S("INSTAGRAM_DIRECTORY");
        metadata["indexSk"] = S(account.DisplayName);
        var uniqueness = new Dictionary<string, AttributeValue>
        {
            ["pk"] = S($"INSTAGRAM_USER#{account.InstagramUserId}"), ["sk"] = S("ACCOUNT"), ["accountId"] = new() { N = context }
        };
        await db.TransactWriteItemsAsync(new TransactWriteItemsRequest
        {
            TransactItems = new[] { metadata, secret, uniqueness }.Select(item => new TransactWriteItem
            {
                Put = new Put { TableName = tableName, Item = item, ConditionExpression = "attribute_not_exists(pk)" }
            }).ToList()
        }, ct);
    }

    // Never expose this method or its return value through an API response.
    public async Task<InstagramCredentials?> GetCredentialsAsync(int id, CancellationToken ct = default)
    {
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        var result = await db.GetItemAsync(new GetItemRequest
        {
            TableName = tableName, ConsistentRead = true,
            Key = new() { ["pk"] = S(AccountKey(id)), ["sk"] = S("CREDENTIALS") }
        }, ct);
        if (result.Item is not { Count: > 0 }) return null;
        var context = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var access = await protector.DecryptAsync(context, result.Item["accessToken"].B.ToArray(), ct);
        var refresh = result.Item.TryGetValue("refreshToken", out var value) ? await protector.DecryptAsync(context, value.B.ToArray(), ct) : null;
        return new(access, refresh);
    }

    public async Task ReplaceCredentialsAsync(int id, InstagramCredentials credentials, CancellationToken ct = default)
    {
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        var context = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var access = await protector.EncryptAsync(context, credentials.AccessToken, ct);
        var refresh = string.IsNullOrWhiteSpace(credentials.RefreshToken) ? null : await protector.EncryptAsync(context, credentials.RefreshToken, ct);
        var item = new Dictionary<string, AttributeValue> { ["pk"] = S(AccountKey(id)), ["sk"] = S("CREDENTIALS"), ["accessToken"] = B(access) };
        if (refresh is not null) item["refreshToken"] = B(refresh);
        // A concurrent deletion must not leave an orphaned secret behind.
        await db.TransactWriteItemsAsync(new TransactWriteItemsRequest
        {
            TransactItems = new()
            {
                new() { ConditionCheck = new ConditionCheck { TableName = tableName, Key = new() { ["pk"] = S(AccountKey(id)), ["sk"] = S("META") }, ConditionExpression = "attribute_exists(pk)" } },
                new() { Put = new Put { TableName = tableName, Item = item, ConditionExpression = "attribute_exists(pk)" } }
            }
        }, ct);
    }
}
