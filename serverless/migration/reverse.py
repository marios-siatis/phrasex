"""Reconstruct SQL rows in an empty, schema-only PostgreSQL restore.

Run during a write/publisher freeze. Configure destination PG* settings and
use --database to confirm the empty target. Uncertain publication states abort
the transaction. Account secrets move directly from KMS to the target database.
"""
import argparse
import os
from datetime import datetime, timezone


def rebuild(table, kms, key_arn, conn, database):
    from psycopg import sql
    if conn.execute("SELECT current_database()").fetchone()[0] != database:
        raise ValueError("Destination database mismatch")
    tables = {name.lower():name for name, in conn.execute(
        "SELECT table_name FROM information_schema.tables WHERE table_schema='public' AND table_type='BASE TABLE'")}
    fields = {}
    for name, column in conn.execute("SELECT table_name,column_name FROM information_schema.columns WHERE table_schema='public'"):
        fields.setdefault(name.lower(), {})[column.lower()] = column
    for name in tables.values():
        if conn.execute(sql.SQL("SELECT EXISTS (SELECT 1 FROM public.{})").format(sql.Identifier(name))).fetchone()[0]:
            raise ValueError("Reverse destination must be empty")

    def insert(name, /, **values):
        columns = [sql.Identifier(fields[name][field]) for field in values]
        statement = sql.SQL("INSERT INTO public.{} ({}) VALUES ({})").format(sql.Identifier(tables[name]),
            sql.SQL(",").join(columns), sql.SQL(",").join(sql.Placeholder() for _ in columns))
        conn.execute(statement, list(values.values()))

    rows = []
    options = {"ConsistentRead":True, "Limit":100}
    while True:
        page = table.scan(**options)
        rows.extend(page["Items"])
        if not page.get("LastEvaluatedKey"):
            break
        options["ExclusiveStartKey"] = page["LastEvaluatedKey"]
    def selected(pk, sk=None):
        return [r for r in rows if r["pk"].startswith(pk) and (sk is None or r["sk"] == sk)]
    def ids(items):
        # New catalogue tags and text quotes have deterministic non-SQL keys.
        keys = sorted(r["sk"] for r in items)
        mapping = {k:int(k) for k in keys if k.isdigit()}
        next_id = max(mapping.values(), default=0)
        for k in keys:
            if k not in mapping:
                next_id += 1
                mapping[k] = next_id
        return mapping
    for r in selected("CATEGORIES"):
        insert("categories",id=int(r["sk"][9:]), name=r["name"])
    for r in selected("USER#", "PROFILE"):
        user = r["pk"][5:]
        insert("users",id=user,email=r["email"],displayname=r["displayName"],passwordhash=r["passwordHash"],isadmin=r["isAdmin"])
        for category in r.get("categoryIds",[]):
            insert("appusercategory",appuserid=user,categoriesid=int(category))
    tags = ids(selected("TAGS"))
    for r in selected("TAGS"):
        insert("tags",id=tags[r["sk"]],name=r["name"])
    texts = selected("TEXTQUOTES")
    text_ids = ids(texts)
    for r in texts:
        insert("textquotes", id=text_ids[r["sk"]], quote=r["quote"],author=r["author"],category=r["category"])
    for r in selected("SITEBRANDINGS"):
        import uuid
        ident = str(uuid.uuid5(uuid.NAMESPACE_URL,"https://phrasex.com/branding")) if r["sk"]=="DEFAULT" else r["sk"]
        insert("sitebrandings",id=ident,title=r["title"],description=r["description"],logoname=r["logoname"])
    for r in selected("QUOTE#","META"):
        if r.get("deleting"):
            raise ValueError("Finish quote deletion before rollback")
        insert("quoteimages",id=r["pk"][6:],quote=r["quote"],author=r["author"],category=r["category"],
               createdbyid=r["createdById"],createdat=r["createdAt"],sourceimageurl=r["sourceImageUrl"],
               finalimageurl=r["finalImageUrl"],attribution=r.get("attribution"),logoname=r["logoName"])
    for r in selected("QUOTE#"):
        if r["sk"].startswith("TAG#"):
            insert("quoteimagetags",quoteimagesid=r["pk"][6:],tagsid=tags[r["sk"][4:]])
    for r in selected("USER#"):
        if r["sk"].startswith("COLLECTION#"):
            if r.get("deleting"):
                raise ValueError("Finish collection deletion before rollback")
            insert("collections",id=r["sk"][11:],createdbyid=r["pk"][5:],createdat=r["createdAt"],name=r["name"])
    for r in selected("USER#"):
        if "#COLLECTION#" in r["pk"] and r["sk"].startswith("IMAGE#"):
            insert("collectionquoteimages",collectionsid=r["pk"].split("#COLLECTION#")[1],quoteimagesid=r["sk"][6:])
    for r in selected("INSTAGRAM#","META"):
        ident = r["pk"][10:]
        if r.get("deleting"):
            raise ValueError("Finish account deletion before rollback")
        secret = table.get_item(Key={"pk":r["pk"],"sk":"CREDENTIALS"},ConsistentRead=True)["Item"]
        def decrypt(field):
            return kms.decrypt(KeyId=key_arn,CiphertextBlob=bytes(secret[field]),EncryptionContext={
                "Application":"PhraseX","Purpose":"InstagramCredential","AccountId":ident})["Plaintext"].decode()
        insert("instagramaccounts",id=int(ident),instagramuserid=r["instagramUserId"],displayname=r["displayName"],
               createdat=r["createdAt"],accesstoken=decrypt("accessToken"),
               refreshtoken=decrypt("refreshToken") if secret.get("refreshToken") else None)
    for r in selected("POST#","META"):
        if r["status"]=="cancelled":
            continue
        if r["status"] not in ("pending","published"):
            raise ValueError("Reconcile uncertain Instagram publication before rollback")
        insert("scheduledposts",id=int(r["pk"][5:]),quoteimageid=r["quoteImageId"],instagramaccountid=int(r["instagramAccountId"]),
               scheduledat=datetime.fromtimestamp(int(r["scheduledAtEpoch"])/1000, timezone.utc),
               createdat=r["createdAt"],posted=r["status"]=="published",instagrammediaid=r.get("mediaId"))
    for name in ("categories","tags","textquotes","instagramaccounts","scheduledposts"):
        seq = conn.execute("SELECT pg_get_serial_sequence(%s,'id')",("public."+tables[name],)).fetchone()[0]
        if seq:
            maximum = conn.execute(sql.SQL("SELECT max(id) FROM public.{}").format(sql.Identifier(tables[name]))).fetchone()[0]
            if maximum:
                conn.execute("SELECT setval(%s,%s,true)",(seq,maximum))


if __name__=="__main__":
    import boto3
    import psycopg
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--database",required=True)
    parser.add_argument("--key-arn",required=True)
    args=parser.parse_args()
    if not args.database.endswith("_rollback"):
        parser.error("Use a fresh schema-only target ending in _rollback")
    with psycopg.connect() as conn:
        conn.execute("SET LOCAL TIME ZONE 'UTC'")
        rebuild(boto3.resource("dynamodb").Table("phrasex-staging-serverless"),boto3.client("kms"),args.key_arn,conn,args.database)
