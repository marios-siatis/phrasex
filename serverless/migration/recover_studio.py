"""Inspect interrupted quote indexing jobs. Resume one with --id UUID --execute."""
import argparse
from datetime import datetime
import hashlib
import uuid


def replay(table, row):
    from boto3.dynamodb.types import TypeSerializer
    ident = row["sk"]
    meta = dict(row, pk="QUOTE#"+ident, sk="META")
    tags = meta.pop("tagNames")
    stamp = datetime.fromisoformat(meta["createdAt"]).strftime("%Y%m%d%H%M%S%f")+"#"+ident
    partitions = {"CATALOG#ALL"}
    for field in ("quote","author","category"):
        value = meta[field].lower()
        partitions.update("CATALOG#GRAM#"+value[i:i+n] for n in (1,2,3) for i in range(len(value)-n+1))
    with table.batch_writer() as batch:
        for pk in partitions:
            batch.put_item(Item=dict(pk=pk,sk=stamp,quoteId=ident))
        for tag in tags:
            tid = hashlib.sha256(tag.encode()).hexdigest().upper()
            batch.put_item(Item=dict(pk="TAGS",sk=tid,name=tag))
            batch.put_item(Item=dict(pk="QUOTE#"+ident,sk="TAG#"+tid))
            batch.put_item(Item=dict(pk="TAG#"+tid,sk="QUOTE#"+ident))
    # Use an independent low-level client so boto3 resource serialization hooks
    # cannot serialize our AttributeValue dictionaries a second time.
    import boto3
    encode = TypeSerializer().serialize
    boto3.client("dynamodb").transact_write_items(TransactItems=[
        {"Put":{"TableName":table.name,"Item":{k:encode(v) for k,v in meta.items()},
                "ConditionExpression":"attribute_not_exists(pk)"}},
        {"Delete":{"TableName":table.name,"Key":{"pk":{"S":"OUTBOX#STUDIO"},"sk":{"S":ident}},
                   "ConditionExpression":"attribute_exists(pk)"}}
    ])


if __name__=="__main__":
    import boto3
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--id",type=uuid.UUID)
    parser.add_argument("--execute",action="store_true")
    args=parser.parse_args()
    table=boto3.resource("dynamodb").Table("phrasex-staging-serverless")
    if args.execute:
        if not args.id:
            parser.error("--execute requires --id")
        row=table.get_item(Key={"pk":"OUTBOX#STUDIO","sk":str(args.id)},ConsistentRead=True).get("Item")
        if row:
            replay(table,row)
    else:
        options=dict(KeyConditionExpression="pk=:p",ExpressionAttributeValues={":p":"OUTBOX#STUDIO"},
                     ProjectionExpression="sk",ConsistentRead=True,Limit=100)
        while True:
            page=table.query(**options)
            for row in page["Items"]:
                print(row["sk"])
            if not page.get("LastEvaluatedKey"):
                break
            options["ExclusiveStartKey"]=page["LastEvaluatedKey"]
