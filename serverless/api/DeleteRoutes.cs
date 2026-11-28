using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using PhraseX.Serverless.Data;

internal static class DeleteRoutes
{
    public static void MapAdminDeletes(this WebApplication app, string table)
    {
        var group = app.MapGroup("/api/admin").RequireCurrentAdmin();
        static Dictionary<string,AttributeValue> Key(string pk,string sk) => new() { ["pk"]=new(pk),["sk"]=new(sk) };
        async IAsyncEnumerable<Dictionary<string,AttributeValue>> Links(IAmazonDynamoDB db,string parent,string prefix,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            Dictionary<string,AttributeValue>? cursor=null;
            do {
                var page=await db.QueryAsync(new QueryRequest { TableName=table,ConsistentRead=true,Limit=50,
                    ExclusiveStartKey=cursor,KeyConditionExpression="pk=:p AND begins_with(sk,:s)",
                    ExpressionAttributeValues=new(){[":p"]=new(parent),[":s"]=new(prefix)} },ct);
                foreach(var row in page.Items) yield return row;
                cursor=page.LastEvaluatedKey;
            } while(cursor?.Count>0);
        }
        async Task<IResult> Delete(IAmazonDynamoDB db,string parent,bool account,CancellationToken ct)
        {
            var key=Key(parent,"META");
            var meta=(await db.GetItemAsync(table,key,true,ct)).Item;
            if(meta.Count==0) return Results.NotFound();
            // Fence new dependent writes before following strongly consistent post references.
            await db.UpdateItemAsync(new UpdateItemRequest { TableName=table, Key=key,
                ConditionExpression="attribute_exists(pk)",UpdateExpression="SET deleting=:yes",
                ExpressionAttributeValues=new(){[":yes"]=new(){BOOL=true}} },ct);
            await foreach(var link in Links(db,parent,"POST#",ct)) {
                var post=(await db.GetItemAsync(table,Key(link["sk"].S,"META"),true,ct)).Item;
                if(post.Count==0 || (account && parent!="INSTAGRAM#"+post["instagramAccountId"].N)) continue;
                if(post["status"].S=="pending") {
                    try { await new ScheduledPostRepository(db,table).CancelAsync(int.Parse(link["sk"].S[5..]),long.Parse(post["version"].N),ct); }
                    catch(TransactionCanceledException e) when(e.CancellationReasons.Any(r=>r.Code=="ConditionalCheckFailed"))
                    { return Results.Conflict(new {message="A schedule changed. Retry after reconciliation."}); }
                } else if(post["status"].S is not ("published" or "cancelled"))
                    return Results.Conflict(new {message="Resolve the in-flight publication before completing deletion."});
            }
            if(account) {
                await db.TransactWriteItemsAsync(new TransactWriteItemsRequest {TransactItems=[
                    new(){Delete=new(){TableName=table,Key=Key(parent,"CREDENTIALS")}},
                    new(){Delete=new(){TableName=table,Key=Key("INSTAGRAM_USER#"+meta["instagramUserId"].S,"ACCOUNT"),
                        ConditionExpression="accountId=:id", ExpressionAttributeValues=new(){[":id"]=new(){N=parent[10..]}}}},
                    new(){Delete=new(){TableName=table,Key=key}}
                ]},ct);
            } else {
                var id=parent[6..];
                var stamp=DateTimeOffset.Parse(meta["createdAt"].S).UtcDateTime.ToString("yyyyMMddHHmmssffffff")+"#"+id;
                foreach(var pk in StudioRoutes.CatalogKeys(meta["quote"].S,meta["author"].S,meta["category"].S))
                    await db.DeleteItemAsync(table,Key(pk,stamp),ct);
                await foreach(var link in Links(db,parent,"TAG#",ct)) {
                    await db.DeleteItemAsync(table,Key(link["sk"].S,parent),ct);
                    await db.DeleteItemAsync(table,Key(parent,link["sk"].S),ct);
                }
                Dictionary<string,AttributeValue>? cursor=null;
                do {
                    var page=await db.QueryAsync(new QueryRequest {TableName=table,IndexName="directory",
                        KeyConditionExpression="indexPk=:p", ExpressionAttributeValues=new(){[":p"]=new("MEMBERSHIPS#"+id)},
                        ExclusiveStartKey=cursor,Limit=100},ct);
                    foreach(var row in page.Items) await db.DeleteItemAsync(table,Key(row["pk"].S,row["sk"].S),ct);
                    cursor=page.LastEvaluatedKey;
                } while(cursor?.Count>0);
                await db.DeleteItemAsync(table,key,ct);
            }
            return Results.NoContent();
        }
        group.MapDelete("/instagramaccounts/{id:int}",(int id,IAmazonDynamoDB db,CancellationToken ct)=>Delete(db,"INSTAGRAM#"+id,true,ct));
        group.MapDelete("/quotes/{id:guid}",(Guid id,IAmazonDynamoDB db,CancellationToken ct)=>Delete(db,"QUOTE#"+id,false,ct));
    }
}
