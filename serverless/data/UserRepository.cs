using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace PhraseX.Serverless.Data;

public record StoredUser(Guid Id, string Email, string DisplayName, string PasswordHash, bool IsAdmin, IReadOnlyList<int>? CategoryIds = null);

/// <summary>Stores users and a transactional email uniqueness reservation.</summary>
public sealed class UserRepository(IAmazonDynamoDB db, string tableName)
{
    private static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();
    private static AttributeValue S(string value) => new() { S = value };

    public async Task CreateAsync(StoredUser user, CancellationToken cancellationToken = default)
    {
        var email = NormalizeEmail(user.Email);
        if (email.Length == 0) throw new ArgumentException("Email is required.", nameof(user));
        var userKey = $"USER#{user.Id:D}";
        var userItem = new Dictionary<string, AttributeValue>
        {
            ["pk"] = S(userKey), ["sk"] = S("PROFILE"), ["email"] = S(email),
            ["displayName"] = S(user.DisplayName), ["passwordHash"] = S(user.PasswordHash),
            ["isAdmin"] = new AttributeValue { BOOL = user.IsAdmin }
        };
        userItem["categoryIds"] = CategoryList(user.CategoryIds ?? Array.Empty<int>());
        userItem["indexPk"] = S("USER_DIRECTORY");
        userItem["indexSk"] = S(email);
        var emailItem = new Dictionary<string, AttributeValue>
        {
            ["pk"] = S($"EMAIL#{email}"), ["sk"] = S("USER"), ["userId"] = S(user.Id.ToString("D"))
        };
        await db.TransactWriteItemsAsync(new TransactWriteItemsRequest
        {
            TransactItems = new List<TransactWriteItem>
            {
                new() { Put = new Put { TableName = tableName, Item = userItem, ConditionExpression = "attribute_not_exists(pk)" } },
                new() { Put = new Put { TableName = tableName, Item = emailItem, ConditionExpression = "attribute_not_exists(pk)" } }
            }
        }, cancellationToken);
    }

    public async Task<StoredUser?> FindByEmailAsync(string email, CancellationToken cancellationToken = default)
    {
        var reservation = await db.GetItemAsync(new GetItemRequest
        {
            TableName = tableName, ConsistentRead = true,
            Key = new() { ["pk"] = S($"EMAIL#{NormalizeEmail(email)}"), ["sk"] = S("USER") }
        }, cancellationToken);
        if (reservation.Item is null || !reservation.Item.TryGetValue("userId", out var id)) return null;
        var user = await FindByIdAsync(Guid.Parse(id.S), cancellationToken);
        return user ?? throw new InvalidOperationException("Email reservation references a missing user.");
    }

    public async Task<StoredUser?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var profile = await db.GetItemAsync(new GetItemRequest
        {
            TableName = tableName, ConsistentRead = true,
            Key = new() { ["pk"] = S($"USER#{id:D}"), ["sk"] = S("PROFILE") }
        }, cancellationToken);
        if (profile.Item is null || profile.Item.Count == 0) return null;
        var item = profile.Item;
        var categories = item.TryGetValue("categoryIds", out var ids) && ids.L is not null
            ? ids.L.Select(x => int.Parse(x.N, System.Globalization.CultureInfo.InvariantCulture)).ToArray()
            : Array.Empty<int>();
        return new StoredUser(id, item["email"].S, item["displayName"].S, item["passwordHash"].S, item["isAdmin"].BOOL, categories);
    }

    public async Task UpdateProfileAsync(Guid id, string displayName, IEnumerable<int> categoryIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(displayName);
        ArgumentNullException.ThrowIfNull(categoryIds);
        var validCategories = await new CategoryRepository(db, tableName).FilterExistingAsync(categoryIds, cancellationToken);
        await db.UpdateItemAsync(new UpdateItemRequest
        {
            TableName = tableName,
            Key = new() { ["pk"] = S($"USER#{id:D}"), ["sk"] = S("PROFILE") },
            ConditionExpression = "attribute_exists(pk)",
            UpdateExpression = "SET displayName = :name, categoryIds = :categories",
            ExpressionAttributeValues = new() { [":name"] = S(displayName.Trim()), [":categories"] = CategoryList(validCategories) }
        }, cancellationToken);
    }

    private static AttributeValue CategoryList(IEnumerable<int> categoryIds) => new()
    {
        L = categoryIds.Distinct().Select(id => new AttributeValue { N = id.ToString(System.Globalization.CultureInfo.InvariantCulture) }).ToList(),
        IsLSet = true
    };
}
