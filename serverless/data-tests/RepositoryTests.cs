using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.KeyManagementService;
using Amazon.KeyManagementService.Model;
using Moq;
using PhraseX.Serverless.Data;
using Xunit;

public class RepositoryTests
{
    [Fact]
    public async Task RescheduleWritesVersionedOutboxInSameTransaction()
    {
        var db = new Mock<IAmazonDynamoDB>();
        TransactWriteItemsRequest? saved = null;
        db.Setup(x => x.TransactWriteItemsAsync(It.IsAny<TransactWriteItemsRequest>(), It.IsAny<CancellationToken>()))
            .Callback<TransactWriteItemsRequest, CancellationToken>((request, _) => saved = request)
            .ReturnsAsync(new TransactWriteItemsResponse());
        await new ScheduledPostRepository(db.Object, "table").RescheduleAsync(17, 3, DateTimeOffset.FromUnixTimeSeconds(2000000000));
        Assert.NotNull(saved);
        Assert.Equal(2, saved.TransactItems.Count);
        var update = Assert.Single(saved.TransactItems, x => x.Update is not null).Update;
        Assert.Contains("#version = :expected", update.ConditionExpression);
        Assert.Equal("4", update.ExpressionAttributeValues[":next"].N);
        var intent = Assert.Single(saved.TransactItems, x => x.Put is not null).Put;
        Assert.Equal("OUTBOX#SCHEDULE", intent.Item["pk"].S);
        Assert.Equal("4", intent.Item["version"].N);
    }
    [Fact]
    public async Task ProfileUpdatePersistsUniqueCategoriesAndRequiresExistingUser()
    {
        var db = new Mock<IAmazonDynamoDB>();
        db.Setup(x => x.GetItemAsync(It.IsAny<GetItemRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetItemResponse { Item = new() { ["pk"] = new AttributeValue { S = "CATEGORIES" } } });
        UpdateItemRequest? saved = null;
        db.Setup(x => x.UpdateItemAsync(It.IsAny<UpdateItemRequest>(), It.IsAny<CancellationToken>()))
            .Callback<UpdateItemRequest, CancellationToken>((request, _) => saved = request)
            .ReturnsAsync(new UpdateItemResponse());
        await new UserRepository(db.Object, "table").UpdateProfileAsync(Guid.NewGuid(), " Name ", new[] { 1, 2, 1 });
        Assert.NotNull(saved);
        Assert.Equal("attribute_exists(pk)", saved.ConditionExpression);
        Assert.Equal("Name", saved.ExpressionAttributeValues[":name"].S);
        Assert.Equal(new[] { "1", "2" }, saved.ExpressionAttributeValues[":categories"].L.Select(x => x.N));
    }

    [Fact]
    public async Task ProfileUpdateIgnoresUnknownCategoriesAndSupportsEmptySelection()
    {
        var db = new Mock<IAmazonDynamoDB>();
        db.Setup(x => x.GetItemAsync(It.IsAny<GetItemRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GetItemRequest request, CancellationToken _) => new GetItemResponse
            {
                Item = request.Key["sk"].S == "CATEGORY#0000000001"
                    ? new() { ["pk"] = new AttributeValue { S = "CATEGORIES" } }
                    : new()
            });
        var updates = new List<UpdateItemRequest>();
        db.Setup(x => x.UpdateItemAsync(It.IsAny<UpdateItemRequest>(), It.IsAny<CancellationToken>()))
            .Callback<UpdateItemRequest, CancellationToken>((request, _) => updates.Add(request))
            .ReturnsAsync(new UpdateItemResponse());
        var users = new UserRepository(db.Object, "table");
        await users.UpdateProfileAsync(Guid.NewGuid(), "Name", new[] { 1, 99 });
        await users.UpdateProfileAsync(Guid.NewGuid(), "Name", Array.Empty<int>());
        Assert.Equal(new[] { "1" }, updates[0].ExpressionAttributeValues[":categories"].L.Select(x => x.N));
        Assert.Empty(updates[1].ExpressionAttributeValues[":categories"].L);
        Assert.True(updates[1].ExpressionAttributeValues[":categories"].IsLSet);
    }
    [Fact]
    public async Task CreatingUserReservesNormalizedEmailInSameTransaction()
    {
        var db = new Mock<IAmazonDynamoDB>();
        TransactWriteItemsRequest? saved = null;
        db.Setup(x => x.TransactWriteItemsAsync(It.IsAny<TransactWriteItemsRequest>(), It.IsAny<CancellationToken>()))
            .Callback<TransactWriteItemsRequest, CancellationToken>((request, _) => saved = request)
            .ReturnsAsync(new TransactWriteItemsResponse());
        var id = Guid.NewGuid();
        await new UserRepository(db.Object, "table").CreateAsync(new(id, " Test@Example.com ", "Name", "hash", false));
        Assert.NotNull(saved);
        Assert.Equal(2, saved.TransactItems.Count);
        Assert.Contains(saved.TransactItems, x => x.Put.Item["pk"].S == "EMAIL#test@example.com" && x.Put.ConditionExpression == "attribute_not_exists(pk)");
        Assert.Contains(saved.TransactItems, x => x.Put.Item["pk"].S == $"USER#{id:D}" && x.Put.Item["passwordHash"].S == "hash");
    }

    [Fact]
    public async Task CredentialsAreEncryptedBeforeTransactionAndNotInMetadata()
    {
        var kms = new Mock<IAmazonKeyManagementService>();
        kms.Setup(x => x.EncryptAsync(It.IsAny<EncryptRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new EncryptResponse { CiphertextBlob = new MemoryStream(new byte[] { 1, 2, 3 }) });
        var db = new Mock<IAmazonDynamoDB>();
        TransactWriteItemsRequest? saved = null;
        db.Setup(x => x.TransactWriteItemsAsync(It.IsAny<TransactWriteItemsRequest>(), It.IsAny<CancellationToken>()))
            .Callback<TransactWriteItemsRequest, CancellationToken>((request, _) => saved = request)
            .ReturnsAsync(new TransactWriteItemsResponse());
        var repository = new InstagramAccountRepository(db.Object, "table", new TokenProtector(kms.Object, "key"));
        await repository.CreateAsync(new(42, "ig-id", "Name", DateTimeOffset.UtcNow), new("secret", null));
        Assert.NotNull(saved);
        Assert.Equal(3, saved.TransactItems.Count);
        var credentials = Assert.Single(saved.TransactItems, x => x.Put.Item["sk"].S == "CREDENTIALS").Put.Item;
        Assert.Equal(new byte[] { 1, 2, 3 }, credentials["accessToken"].B.ToArray());
        Assert.DoesNotContain(saved.TransactItems.SelectMany(x => x.Put.Item.Values), value => value.S == "secret");
        kms.Verify(x => x.EncryptAsync(It.Is<EncryptRequest>(r => r.EncryptionContext["AccountId"] == "42"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ReplacingCredentialsRequiresExistingAccountAndNeverWritesPlaintext()
    {
        var kms = new Mock<IAmazonKeyManagementService>();
        kms.Setup(x => x.EncryptAsync(It.IsAny<EncryptRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new EncryptResponse { CiphertextBlob = new MemoryStream(new byte[] { 4, 5, 6 }) });
        var db = new Mock<IAmazonDynamoDB>();
        TransactWriteItemsRequest? saved = null;
        db.Setup(x => x.TransactWriteItemsAsync(It.IsAny<TransactWriteItemsRequest>(), It.IsAny<CancellationToken>()))
            .Callback<TransactWriteItemsRequest, CancellationToken>((request, _) => saved = request)
            .ReturnsAsync(new TransactWriteItemsResponse());
        var repository = new InstagramAccountRepository(db.Object, "table", new TokenProtector(kms.Object, "key"));

        await repository.ReplaceCredentialsAsync(42, new("access-secret", "refresh-secret"));

        Assert.NotNull(saved);
        var check = Assert.Single(saved.TransactItems, x => x.ConditionCheck is not null).ConditionCheck;
        Assert.Equal("attribute_exists(pk)", check.ConditionExpression);
        var put = Assert.Single(saved.TransactItems, x => x.Put is not null).Put;
        Assert.Equal("attribute_exists(pk)", put.ConditionExpression);
        Assert.Equal(new byte[] { 4, 5, 6 }, put.Item["accessToken"].B.ToArray());
        Assert.Equal(new byte[] { 4, 5, 6 }, put.Item["refreshToken"].B.ToArray());
        Assert.DoesNotContain(put.Item.Values, value => value.S is "access-secret" or "refresh-secret");
        kms.Verify(x => x.EncryptAsync(It.Is<EncryptRequest>(r => r.EncryptionContext["AccountId"] == "42"), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ClaimRejectedByConditionalWriteIsNotTreatedAsClaimed()
    {
        var db = new Mock<IAmazonDynamoDB>();
        db.Setup(x => x.UpdateItemAsync(It.IsAny<UpdateItemRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ConditionalCheckFailedException("Already claimed"));
        var claims = new PostClaims(db.Object, "table");
        Assert.False(await claims.TryClaimAsync("123", 2, "claim-a", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task ClaimChecksVersionStatusAndScheduledTimeAtomically()
    {
        var db = new Mock<IAmazonDynamoDB>();
        UpdateItemRequest? saved = null;
        db.Setup(x => x.UpdateItemAsync(It.IsAny<UpdateItemRequest>(), It.IsAny<CancellationToken>()))
            .Callback<UpdateItemRequest, CancellationToken>((request, _) => saved = request)
            .ReturnsAsync(new UpdateItemResponse());
        var claims = new PostClaims(db.Object, "table");
        Assert.True(await claims.TryClaimAsync("123", 2, "claim-a", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1)));
        Assert.NotNull(saved);
        Assert.Contains("#status = :pending", saved.ConditionExpression);
        Assert.Contains("#version = :version", saved.ConditionExpression);
        Assert.Contains("scheduledAtEpoch <= :now", saved.ConditionExpression);
    }
}
