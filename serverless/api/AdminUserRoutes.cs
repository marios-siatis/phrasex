using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using PhraseX.Serverless.Data;

internal static class AdminUserRoutes
{
    internal record Create(string Email, string Password, string? DisplayName, bool IsAdmin);
    internal record Edit(string? DisplayName, bool? IsAdmin);
    static object Public(StoredUser u) => new { u.Id, u.Email, u.DisplayName, u.IsAdmin };

    public static RouteGroupBuilder RequireCurrentAdmin(this RouteGroupBuilder group)
    {
        group.RequireAuthorization();
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id)) return Results.Unauthorized();
            var users = http.RequestServices.GetRequiredService<UserRepository>();
            if ((await users.FindByIdAsync(id, http.RequestAborted))?.IsAdmin != true) return Results.Forbid();
            return await next(context);
        });
        return group;
    }

    public static void MapAdminUsers(this WebApplication app, string table)
    {
        var group = app.MapGroup("/api/admin/users").RequireCurrentAdmin();
        group.MapGet("", async (UserRepository users, IAmazonDynamoDB db, CancellationToken ct) =>
        {
            List<object> result = [];
            Dictionary<string, AttributeValue>? cursor = null;
            do
            {
                var page = await db.QueryAsync(new QueryRequest { TableName = table, IndexName = "directory",
                    KeyConditionExpression = "indexPk = :p", ExpressionAttributeValues = new() { [":p"] = new("USER_DIRECTORY") },
                    ExclusiveStartKey = cursor, Limit = 100 }, ct);
                foreach (var key in page.Items)
                {
                    var u = await users.FindByIdAsync(Guid.Parse(key["pk"].S[5..]), ct);
                    if (u != null) result.Add(Public(u));
                }
                cursor = page.LastEvaluatedKey;
            } while (cursor?.Count > 0);
            return result;
        });
        group.MapPost("", async (Create input, UserRepository users, PasswordHasher<StoredUser> hasher, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.Email) || string.IsNullOrWhiteSpace(input.Password)) return Results.BadRequest();
            var u = new StoredUser(Guid.NewGuid(), input.Email.Trim().ToLowerInvariant(), input.DisplayName?.Trim() ?? "", "", input.IsAdmin);
            u = u with { PasswordHash = hasher.HashPassword(u, input.Password) };
            try { await users.CreateAsync(u, ct); }
            catch (TransactionCanceledException e) when (e.CancellationReasons.Any(r => r.Code == "ConditionalCheckFailed"))
            { return Results.Conflict(new { message = "Email is already registered." }); }
            return Results.Created($"/api/admin/users/{u.Id}", Public(u));
        });
        group.MapPut("/{id:guid}", async (Guid id, Edit edit, UserRepository users, IAmazonDynamoDB db, CancellationToken ct) =>
        {
            var u = await users.FindByIdAsync(id, ct);
            if (u == null) return Results.NotFound();
            List<string> fields = [];
            Dictionary<string, AttributeValue> values = [];
            if (edit.DisplayName != null) { fields.Add("displayName = :n"); values[":n"] = new(edit.DisplayName.Trim()); }
            if (edit.IsAdmin.HasValue) { fields.Add("isAdmin = :a"); values[":a"] = new() { BOOL = edit.IsAdmin.Value }; }
            if (fields.Count > 0)
            {
                try
                {
                    await db.UpdateItemAsync(new UpdateItemRequest { TableName = table,
                        Key = new() { ["pk"] = new($"USER#{id:D}"), ["sk"] = new("PROFILE") },
                        ConditionExpression = "attribute_exists(pk)", UpdateExpression = "SET " + string.Join(", ", fields),
                        ExpressionAttributeValues = values }, ct);
                }
                catch (ConditionalCheckFailedException) { return Results.NotFound(); }
            }
            return Results.Ok(Public(u with { IsAdmin = edit.IsAdmin ?? u.IsAdmin, DisplayName = edit.DisplayName?.Trim() ?? u.DisplayName }));
        });
        group.MapDelete("/{id:guid}", async (Guid id, ClaimsPrincipal principal, UserRepository users, IAmazonDynamoDB db, CancellationToken ct) =>
        {
            if (id.ToString() == principal.FindFirstValue(ClaimTypes.NameIdentifier)) return Results.BadRequest(new { message = "You cannot delete your own account." });
            var u = await users.FindByIdAsync(id, ct);
            if (u == null) return Results.NotFound();
            try
            {
                await db.TransactWriteItemsAsync(new TransactWriteItemsRequest { TransactItems = [
                    new() { Delete = new() { TableName = table, Key = new() { ["pk"] = new($"USER#{id:D}"), ["sk"] = new("PROFILE") }, ConditionExpression = "attribute_exists(pk)" } },
                    new() { Delete = new() { TableName = table, Key = new() { ["pk"] = new($"EMAIL#{u.Email}"), ["sk"] = new("USER") },
                        ConditionExpression = "userId = :id", ExpressionAttributeValues = new() { [":id"] = new(id.ToString()) } } }
                ] }, ct);
            }
            catch (TransactionCanceledException e) when (e.CancellationReasons.Any(r => r.Code == "ConditionalCheckFailed"))
            { return Results.Conflict(); }
            return Results.NoContent();
        });
    }
}
