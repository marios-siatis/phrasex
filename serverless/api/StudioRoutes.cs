using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using PhraseX.Api;

internal static class StudioRoutes
{
    internal record Submission(string ImageUrl, string Quote, string Author, string Category, string? Attribution, string? LogoName, bool Force = false);
    internal record Candidate(string Type, string Id, string Quote, string Author, string Category, string? FinalImageUrl);
    static Dictionary<string,AttributeValue> Key(string pk, string sk) => new() { ["pk"] = new(pk), ["sk"] = new(sk) };

    static async IAsyncEnumerable<Dictionary<string,AttributeValue>> Partition(IAmazonDynamoDB db, string table, string pk,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        Dictionary<string, AttributeValue>? cursor = null;
        do {
            var page = await db.QueryAsync(new QueryRequest { TableName = table, KeyConditionExpression = "pk = :p",
                ExpressionAttributeValues = new() { [":p"] = new(pk) }, Limit = 100,
                ExclusiveStartKey = cursor, ScanIndexForward = false, ConsistentRead = true }, ct);
            foreach (var row in page.Items) yield return row;
            cursor = page.LastEvaluatedKey;
        } while (cursor?.Count > 0);
    }

    static async IAsyncEnumerable<Candidate> Candidates(IAmazonDynamoDB db, string table, bool images,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var row in Partition(db, table, images ? "CATALOG#ALL" : "TEXTQUOTES", ct))
        {
            var id = images ? row["quoteId"].S : row["sk"].S;
            var data = images ? (await db.GetItemAsync(table, Key("QUOTE#" + id,"META"), true, ct)).Item : row;
            if (data.Count > 0 && !data.ContainsKey("deleting")) yield return new(images ? "image" : "text", id, data["quote"].S,
                data["author"].S, data["category"].S, data.GetValueOrDefault("finalImageUrl")?.S);
        }
    }

    public static void MapStudio(this WebApplication app, string table)
    {
        var group = app.MapGroup("/api/admin").RequireCurrentAdmin();
        var threshold = app.Configuration.GetValue("ThresholdQuoteSimilarity", .75);
        group.MapGet("/quoteimages", async (IAmazonDynamoDB db, CancellationToken ct) =>
        {
            List<Candidate> rows = [];
            await foreach (var quote in Candidates(db,table,true,ct)) rows.Add(quote);
            return rows;
        });
        group.MapPost("/textquotes/upload", async (HttpRequest request, IAmazonDynamoDB db, CancellationToken ct) =>
        {
            if (!request.HasFormContentType) return Results.BadRequest();
            var file = (await request.ReadFormAsync(ct)).Files.GetFile("file");
            if (file == null || file.Length == 0 || file.Length > 4_000_000) return Results.BadRequest();
            using var reader = new StreamReader(file.OpenReadStream());
            var headers = QuoteMatching.ParseCsvLine(await reader.ReadLineAsync(ct) ?? "").Select(s=>s.Trim().ToLowerInvariant()).ToList();
            int q = headers.IndexOf("quote"), a = headers.IndexOf("author"), c = headers.IndexOf("category");
            if (Math.Min(q,Math.Min(a,c)) < 0) return Results.BadRequest(new { message = "CSV header must contain Quote, Author, and Category columns." });
            List<string> known = [];
            await foreach (var text in Candidates(db,table,false,ct)) known.Add(text.Quote);
            List<object> duplicates = [];
            int inserted = 0;
            while (await reader.ReadLineAsync(ct) is string line)
            {
                var values = QuoteMatching.ParseCsvLine(line);
                if (values.Length <= Math.Max(q,Math.Max(a,c))) continue;
                var quote = values[q].Trim();
                var author = values[a].Trim();
                var category = values[c].Trim();
                if (quote.Length == 0) continue;
                if (known.Any(k => QuoteMatching.StringSimilarity(k,quote) >= threshold))
                { duplicates.Add(new { quote, author, category }); continue; }
                var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(quote.ToLowerInvariant())));
                var row = Key("TEXTQUOTES","IMPORT#" + digest);
                row["quote"] = new(quote); row["author"] = new(author); row["category"] = new(category);
                try { await db.PutItemAsync(new PutItemRequest { TableName=table, Item=row, ConditionExpression="attribute_not_exists(pk)" },ct); inserted++; }
                catch (ConditionalCheckFailedException) { duplicates.Add(new { quote,author,category }); }
                known.Add(quote);
            }
            return Results.Ok(new { inserted, duplicates });
        });
        group.MapPost("/quotes", async (Submission input, HttpRequest request, ClaimsPrincipal principal, ImageComposer composer, IAmazonDynamoDB db, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.Quote) || string.IsNullOrWhiteSpace(input.Author) || string.IsNullOrWhiteSpace(input.Category)
                || !Uri.TryCreate(input.ImageUrl,UriKind.Absolute,out var source) || source.Scheme != "https" || source.Host != "images.pexels.com")
                return Results.BadRequest(new { message = "Choose a Pexels image and supply quote, author and category." });
            var quote = input.Quote.Trim(); var author = input.Author.Trim(); var category = input.Category.Trim();
            var valid = false;
            await foreach (var cat in Partition(db,table,"CATEGORIES",ct)) if (cat["name"].S == category) { valid=true; break; }
            if (!valid) return Results.BadRequest(new { message = "Category does not exist." });
            if (!input.Force)
            {
                List<Candidate> similar = [];
                foreach (var images in new[] {true,false})
                    await foreach (var candidate in Candidates(db,table,images,ct))
                        if (QuoteMatching.StringSimilarity(candidate.Quote,quote) >= threshold) similar.Add(candidate);
                if (similar.Count > 0) return Results.BadRequest(new { message="Similar quotes already exist.", similar });
            }
            var logo = input.LogoName;
            if (string.IsNullOrWhiteSpace(logo))
                await foreach (var branding in Partition(db,table,"SITEBRANDINGS",ct)) { logo=branding["logoname"].S; break; }
            logo ??= "phrasex.png";
            if (logo != Path.GetFileName(logo) || !File.Exists(Path.Combine(AppContext.BaseDirectory,"logos",logo)))
                return Results.BadRequest(new { message="Choose an available logo." });
            var image = await composer.ComposeAndStore(input.ImageUrl, quote, logo, author, ct);
            var now = DateTimeOffset.UtcNow;
            var id = Guid.NewGuid().ToString();
            var stamp = now.ToString("yyyyMMddHHmmssffffff") + "#" + id;
            var meta = Key("QUOTE#" + id,"META");
            var owner = principal.FindFirstValue(ClaimTypes.NameIdentifier)!;
            foreach (var (field,value) in new Dictionary<string,string> { ["quote"]=quote,["author"]=author,["category"]=category,
                ["finalImageUrl"]=image,["sourceImageUrl"]=input.ImageUrl,["createdAt"]=now.ToString("O"),["logoName"]=logo,["createdById"]=owner })
                meta[field]=new(value);
            if (input.Attribution != null) meta["attribution"]=new(input.Attribution);
            var indexes = CatalogKeys(quote,author,category);
            var writes = indexes.Select(pk => { var row=Key(pk,stamp); row["quoteId"]=new(id); return row; }).ToList();
            var tagNames = request.Query["tags"].ToString().Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).Distinct().ToList();
            var job = new Dictionary<string,AttributeValue>(meta) { ["pk"]=new("OUTBOX#STUDIO"), ["sk"]=new(id),
                ["tagNames"]=new(){ L=tagNames.Select(t=>new AttributeValue(t)).ToList(), IsLSet=true } };
            await db.PutItemAsync(new PutItemRequest { TableName=table,Item=job,ConditionExpression="attribute_not_exists(pk)" },ct);
            foreach (var tag in tagNames)
            {
                var tid=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tag)));
                var tagRow=Key("TAGS",tid); tagRow["name"]=new(tag); writes.Add(tagRow);
                writes.Add(Key("QUOTE#"+id,"TAG#"+tid)); writes.Add(Key("TAG#"+tid,"QUOTE#"+id));
            }
            foreach (var chunk in writes.Chunk(25))
            {
                var pending = new Dictionary<string,List<WriteRequest>> { [table]=chunk.Select(r=>new WriteRequest(new PutRequest(r))).ToList() };
                for (int retry=0; pending.Values.Any(v=>v.Count>0); retry++)
                {
                    if (retry==6) throw new InvalidOperationException("Catalogue indexing timed out");
                    if (retry>0) await Task.Delay(50*(1<<retry),ct);
                    pending=(await db.BatchWriteItemAsync(pending,ct)).UnprocessedItems;
                }
            }
            await db.TransactWriteItemsAsync(new TransactWriteItemsRequest { TransactItems = [
                new(){Put=new(){TableName=table,Item=meta,ConditionExpression="attribute_not_exists(pk)"}},
                new(){Delete=new(){TableName=table,Key=Key("OUTBOX#STUDIO",id),ConditionExpression="attribute_exists(pk)"}}
            ] },ct);
            var user=(await db.GetItemAsync(table,Key("USER#"+owner,"PROFILE"),ct)).Item;
            return Results.Created($"/api/quotes/{id}",new {id,quote,author,finalImageUrl=image,input.Attribution,creator=user["displayName"].S});
        });
    }

    internal static HashSet<string> CatalogKeys(params string[] fields)
    {
        var indexes = new HashSet<string> { "CATALOG#ALL" };
        foreach (var value in fields)
        {
            var runes = value.ToLowerInvariant().EnumerateRunes().ToArray();
            for (int i=0;i<runes.Length;i++)
                for (int n=1;n<=3 && i+n<=runes.Length;n++)
                    indexes.Add("CATALOG#GRAM#" + string.Concat(runes[i..(i+n)]));
        }
        return indexes;
    }
}
