using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.IdentityModel.Tokens;
using PhraseX.Api;
using PhraseX.Serverless.Data;

var builder = WebApplication.CreateBuilder(args);
// OAuth callbacks carry short-lived codes and state in their query string.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
var config = builder.Configuration;
if (config["API_CONFIG_SECRET"] is string secretId)
{
    using var secrets = new Amazon.SecretsManager.AmazonSecretsManagerClient();
    var secret = await secrets.GetSecretValueAsync(new Amazon.SecretsManager.Model.GetSecretValueRequest { SecretId = secretId });
    using var stream = new MemoryStream(Encoding.UTF8.GetBytes(secret.SecretString));
    config.AddJsonStream(stream);
}
var table = config["TABLE"] ?? throw new InvalidOperationException("Configure TABLE.");
var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(config["Jwt:Key"] ?? throw new InvalidOperationException("Configure Jwt:Key.")));
var issuer = config["Jwt:Issuer"] ?? "PhraseX";
var audience = config["Jwt:Audience"] ?? "PhraseX.Web";
builder.Services.AddAWSLambdaHosting(LambdaEventSource.HttpApi);
builder.Services.AddSingleton<IAmazonDynamoDB>(_ =>
    builder.Environment.IsDevelopment() && config["DynamoLocalUrl"] is string endpoint
        ? new AmazonDynamoDBClient("fixture", "fixture", new AmazonDynamoDBConfig { ServiceURL=endpoint, AuthenticationRegion="eu-west-2" })
        : new AmazonDynamoDBClient());
builder.Services.AddSingleton(s => new UserRepository(s.GetRequiredService<IAmazonDynamoDB>(), table));
builder.Services.AddSingleton<Amazon.KeyManagementService.IAmazonKeyManagementService>(_ => new Amazon.KeyManagementService.AmazonKeyManagementServiceClient());
builder.Services.AddSingleton(s => new InstagramAccountRepository(s.GetRequiredService<IAmazonDynamoDB>(), table,
    new TokenProtector(s.GetRequiredService<Amazon.KeyManagementService.IAmazonKeyManagementService>(), config["KEY_ARN"] ?? throw new InvalidOperationException("Configure KEY_ARN."))));
builder.Services.AddSingleton(s => new CollectionRepository(s.GetRequiredService<IAmazonDynamoDB>(), table));
builder.Services.AddSingleton(s => new CategoryRepository(s.GetRequiredService<IAmazonDynamoDB>(), table));
builder.Services.AddSingleton<PasswordHasher<StoredUser>>();
builder.Services.AddHttpClient<PexelsClient>();
builder.Services.AddSingleton<Amazon.S3.IAmazonS3>(_ => new Amazon.S3.AmazonS3Client());
builder.Services.AddHttpClient<ImageComposer>().ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
    options.TokenValidationParameters = new TokenValidationParameters {
        ValidIssuer = issuer, ValidAudience = audience, IssuerSigningKey = signingKey,
        ValidateIssuerSigningKey = true, ValidateLifetime = true, ValidAlgorithms = [SecurityAlgorithms.HmacSha256]
    });
builder.Services.AddAuthorization();
var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapPost("/api/auth/register", async (Registration body, UserRepository users, PasswordHasher<StoredUser> hasher, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(body.Email) || string.IsNullOrWhiteSpace(body.DisplayName) || body.Password is not { Length: >= 8 })
        return Results.BadRequest();
    var user = new StoredUser(Guid.NewGuid(), body.Email.Trim().ToLowerInvariant(), body.DisplayName.Trim(), "", false);
    user = user with { PasswordHash = hasher.HashPassword(user, body.Password) };
    try { await users.CreateAsync(user, ct); }
    catch (TransactionCanceledException e) when (e.CancellationReasons.Any(r => r.Code == "ConditionalCheckFailed"))
    { return Results.Conflict(new { message = "Email is already registered." }); }
    return IssueToken(user);
});
app.MapPost("/api/auth/login", async (Login body, UserRepository users, PasswordHasher<StoredUser> hasher, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(body.Email) || string.IsNullOrEmpty(body.Password)) return Results.Unauthorized();
    var user = await users.FindByEmailAsync(body.Email, ct);
    return user is null || hasher.VerifyHashedPassword(user, user.PasswordHash, body.Password) == PasswordVerificationResult.Failed
        ? Results.Unauthorized() : IssueToken(user);
});
app.MapGet("/api/categories", async (CategoryRepository categories, CancellationToken ct) =>
{
    var items = new List<StoredCategory>();
    CategoryPage page;
    Dictionary<string,AttributeValue>? cursor = null;
    do {
        page = await categories.ListAsync(100, cursor, ct);
        items.AddRange(page.Items);
        cursor = page.NextKey;
    } while (cursor is not null);
    return items.OrderBy(c => c.Name);
});
app.MapGet("/api/profile", async (ClaimsPrincipal principal, UserRepository users, CancellationToken ct) =>
{
    if (!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id)) return Results.Unauthorized();
    var user = await users.FindByIdAsync(id, ct);
    return user is null ? Results.Unauthorized() : Results.Ok(Profile(user));
}).RequireAuthorization();
app.MapPut("/api/profile", async (ProfileEdit edit, ClaimsPrincipal principal, UserRepository users, CancellationToken ct) =>
{
    if (!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id)) return Results.Unauthorized();
    if (edit.DisplayName is null || edit.CategoryIds is null || edit.CategoryIds.Distinct().Count() > 100) return Results.BadRequest();
    try { await users.UpdateProfileAsync(id, edit.DisplayName, edit.CategoryIds, ct); }
    catch (ConditionalCheckFailedException) { return Results.Unauthorized(); }
    var user = await users.FindByIdAsync(id, ct);
    return user is null ? Results.Unauthorized() : Results.Ok(Profile(user));
}).RequireAuthorization();
app.MapGet("/api/images/search", (string q, PexelsClient pexels, CancellationToken ct) => pexels.Search(q, 18, ct)).RequireAuthorization();
app.MapBranding(table);
app.MapCatalog(table);
app.MapCollections(table);
app.MapAdminUsers(table);
app.MapInstagram(table);
app.MapStudio(table);
app.MapSchedules(table);
app.MapAdminDeletes(table);
app.Run();

IResult IssueToken(StoredUser user)
{
    var jwt = new JwtSecurityToken(issuer, audience,
        [new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()), new Claim(ClaimTypes.Email, user.Email), new Claim("admin", user.IsAdmin.ToString())],
        expires: DateTime.UtcNow.AddDays(7), signingCredentials: new SigningCredentials(signingKey, SecurityAlgorithms.HmacSha256));
    return Results.Ok(new { token = new JwtSecurityTokenHandler().WriteToken(jwt), user = Profile(user) });
}
static object Profile(StoredUser u) => new { u.Id, u.Email, u.DisplayName, u.IsAdmin, categoryIds = u.CategoryIds ?? [] };
record Registration(string Email, string Password, string DisplayName);
record Login(string Email, string Password);
record ProfileEdit(string DisplayName, int[] CategoryIds);
