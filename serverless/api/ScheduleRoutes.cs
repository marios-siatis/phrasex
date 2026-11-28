using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using PhraseX.Serverless.Data;
using System.Security.Cryptography;

internal static class ScheduleRoutes
{
    internal record Input(Guid QuoteImageId, int InstagramAccountId, DateTime ScheduledAt);
    internal record Image(Guid Id, string Quote, string Author, string Category, string FinalImageUrl);
    internal record Summary(int Id, Guid QuoteImageId, int InstagramAccountId, string InstagramAccountDisplayName,
        DateTimeOffset ScheduledAt, bool Posted, DateTimeOffset CreatedAt, Image QuoteImage);

    public static void MapSchedules(this WebApplication app, string table)
    {
        var routes=app.MapGroup("/api/admin/scheduledposts").RequireCurrentAdmin();
        routes.AddEndpointFilter(async (context,next) => {
            try { return await next(context); }
            catch (TransactionCanceledException e) when (e.CancellationReasons.Any(r=>r.Code=="ConditionalCheckFailed"))
            { return Results.Conflict(new { message="The schedule or its source changed. Reload and try again." }); }
        });
        async Task<Dictionary<string,AttributeValue>> Read(IAmazonDynamoDB db,string pk,string sk,CancellationToken ct) =>
            (await db.GetItemAsync(table,new Dictionary<string,AttributeValue>{["pk"]=new(pk),["sk"]=new(sk)},true,ct)).Item;

        async Task<Summary?> Describe(IAmazonDynamoDB db,int id,Dictionary<string,AttributeValue> post,CancellationToken ct)
        {
            if (post.Count==0 || post["status"].S=="cancelled") return null;
            var imageId=Guid.Parse(post["quoteImageId"].S);
            var accountId=int.Parse(post["instagramAccountId"].N);
            var q=await Read(db,"QUOTE#"+imageId,"META",ct);
            var a=await Read(db,"INSTAGRAM#"+accountId,"META",ct);
            if (q.Count==0 || a.Count==0) return null;
            return new(id,imageId,accountId,a["displayName"].S,
                DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(post["scheduledAtEpoch"].N)),
                post["status"].S=="published",DateTimeOffset.Parse(post["createdAt"].S),
                new(imageId,q["quote"].S,q["author"].S,q["category"].S,q["finalImageUrl"].S));
        }
        routes.MapGet("",async (IAmazonDynamoDB db,CancellationToken ct) => {
            List<Summary> posts=[];
            Dictionary<string,AttributeValue>? cursor=null;
            do {
                var page=await db.QueryAsync(new QueryRequest { TableName=table, IndexName="directory", Limit=100,
                    ExclusiveStartKey=cursor, KeyConditionExpression="indexPk = :p",
                    ExpressionAttributeValues=new(){[":p"]=new("POST_DIRECTORY")} },ct);
                foreach(var index in page.Items) {
                    var key=index["pk"].S;
                    var post=await Describe(db,int.Parse(key[5..]),await Read(db,key,"META",ct),ct);
                    if(post!=null) posts.Add(post);
                }
                cursor=page.LastEvaluatedKey;
            } while(cursor?.Count>0);
            return posts.OrderByDescending(p=>p.ScheduledAt);
        });
        async Task<IResult> Save(int? id,Input input,IAmazonDynamoDB db,CancellationToken ct)
        {
            if (input.ScheduledAt.Kind==DateTimeKind.Unspecified) return Results.BadRequest(new { message="Include a timezone." });
            var repo=new ScheduledPostRepository(db,table);
            int? replaced=null;
            if (id==null) {
                var active=await Read(db,"ACTIVE#"+input.QuoteImageId,"POST",ct);
                if(active.Count>0) id=int.Parse(active["postId"].N);
                if(id.HasValue) {
                    var previous=await Read(db,"POST#"+id,"META",ct);
                    if(previous.Count>0 && previous["status"].S is "cancelled" or "published") {replaced=id;id=null;}
                }
            }
            if(id.HasValue) {
                var post=await Read(db,"POST#"+id,"META",ct);
                if(post.Count==0) return Results.NotFound();
                if(post["quoteImageId"].S!=input.QuoteImageId.ToString() || post["status"].S!="pending")
                    return Results.BadRequest(new { message="Only a pending post for the same quote can be rescheduled." });
                await repo.RescheduleAsync(id.Value,long.Parse(post["version"].N),input.ScheduledAt,ct,input.InstagramAccountId);
                return Results.NoContent();
            }
            var newId=RandomNumberGenerator.GetInt32(1,int.MaxValue);
            await repo.CreateAsync(new(newId,input.QuoteImageId,input.InstagramAccountId,input.ScheduledAt),ct,replaced);
            return Results.Created($"/api/admin/scheduledposts/{newId}",
                await Describe(db,newId,await Read(db,"POST#"+newId,"META",ct),ct));
        }
        routes.MapPost("",(Input input,IAmazonDynamoDB db,CancellationToken ct)=>Save(null,input,db,ct));
        routes.MapPut("/{id:int}",(int id,Input input,IAmazonDynamoDB db,CancellationToken ct)=>Save(id,input,db,ct));
        routes.MapDelete("/{id:int}",async (int id,IAmazonDynamoDB db,CancellationToken ct)=>{
            var row=await Read(db,"POST#"+id,"META",ct);
            if(row.Count==0) return Results.NotFound();
            if(row["status"].S=="cancelled") return Results.NoContent();
            await new ScheduledPostRepository(db,table).CancelAsync(id,long.Parse(row["version"].N),ct);
            return Results.NoContent();
        });
    }
}
