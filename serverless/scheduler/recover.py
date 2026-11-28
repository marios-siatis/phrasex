"""Replay durable staging intents or classify uncertain publication outcomes.

Pass --execute to write. Recovery never creates an Instagram publication.
An Instagram container reporting PUBLISHED is recorded as publication evidence.
"""
import argparse
import json
import os
import time
from urllib.request import Request, urlopen

from worker import dispatch


def replay(table, client, scheduler, env, execute):
    options = {"KeyConditionExpression":"pk = :pk", "ExpressionAttributeValues":{":pk":"OUTBOX#SCHEDULE"},
               "ConsistentRead":True, "Limit":50}
    while True:
        page = table.query(**options)
        for item in page["Items"]:
            print("schedule intent", item["postId"], item["version"], item["action"])
            if execute:
                from boto3.dynamodb.types import TypeSerializer
                serializer = TypeSerializer()
                dispatch({k: serializer.serialize(v) for k,v in item.items()}, scheduler, client, env, time.time())
        if not page.get("LastEvaluatedKey"):
            break
        options["ExclusiveStartKey"] = page["LastEvaluatedKey"]


def graph_get(path, token):
    request = Request("https://graph.instagram.com/" + os.environ.get("GRAPH_VERSION","v24.0") + "/" + path,
                      headers={"Authorization":"Bearer " + token})
    with urlopen(request, timeout=10) as response:
        return json.load(response)


def activate_import(table, client, post_id, execute):
    """Enqueue a reconciled imported post once while its original version is pending."""
    pk = f"POST#{post_id}"
    post = table.get_item(Key={"pk":pk,"sk":"META"}, ConsistentRead=True).get("Item", {})
    if post.get("status") != "pending" or post.get("version") != 1:
        raise ValueError("Expected an imported pending post at version one")
    if post.get("activated") or not post.get("imported"):
        raise ValueError("Post already activated or created through the API")
    if execute:
        client.transact_write_items(TransactItems=[
            {"Update":{"TableName":table.name,"Key":{"pk":{"S":pk},"sk":{"S":"META"}},
                       "ConditionExpression":"#s=:pending AND #v=:one AND imported=:yes AND attribute_not_exists(activated)",
                       "UpdateExpression":"SET activated=:yes","ExpressionAttributeNames":{"#s":"status","#v":"version"},
                       "ExpressionAttributeValues":{":pending":{"S":"pending"},":one":{"N":"1"},":yes":{"BOOL":True}}}},
            {"Put":{"TableName":table.name,"ConditionExpression":"attribute_not_exists(pk)",
                    "Item":{"pk":{"S":"OUTBOX#SCHEDULE"},"sk":{"S":f"POST#{post_id:010}#VERSION#{1:020}"},
                            "postId":{"N":str(post_id)},"version":{"N":"1"},"action":{"S":"upsert"},
                            "scheduledAtEpoch":{"N":str(post["scheduledAtEpoch"])}}}}
        ])
    return "enqueued" if execute else "eligible"


def reconcile(table, kms, post_id, execute):
    key = {"pk":f"POST#{post_id}", "sk":"META"}
    row = table.get_item(Key=key, ConsistentRead=True)["Item"]
    status = row["status"]
    if status not in ("claimed","container_created","needs_reconciliation"):
        return status
    if status != "needs_reconciliation" and row["leaseUntilEpoch"] > int(time.time()*1000):
        return "active lease"
    outcome = "needs_reconciliation"
    evidence = "missing_container"
    if row.get("containerId"):
        account_id = str(row["instagramAccountId"])
        secret = table.get_item(Key={"pk":"INSTAGRAM#"+account_id,"sk":"CREDENTIALS"}, ConsistentRead=True)["Item"]
        token = kms.decrypt(KeyId=os.environ["KEY_ARN"], CiphertextBlob=bytes(secret["accessToken"]),
            EncryptionContext={"Application":"PhraseX","Purpose":"InstagramCredential","AccountId":account_id})["Plaintext"].decode()
        container = str(int(row["containerId"]))
        evidence = graph_get(container+"?fields=status_code", token).get("status_code", "UNKNOWN")
        if evidence == "PUBLISHED":
            outcome = "published"
    if execute:
        table.update_item(Key=key, UpdateExpression="SET #s=:outcome, reconciliationEvidence=:evidence",
            ConditionExpression="#s=:old AND claimId=:claim AND #v=:version",
            ExpressionAttributeNames={"#s":"status","#v":"version"},
            ExpressionAttributeValues={":outcome":outcome,":evidence":evidence,":old":status,
                                       ":claim":row["claimId"],":version":row["version"]})
    return outcome


if __name__ == "__main__":
    import boto3
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--execute", action="store_true")
    action = parser.add_mutually_exclusive_group(required=True)
    action.add_argument("--replay-outbox", action="store_true")
    action.add_argument("--reconcile-post", type=int)
    action.add_argument("--activate-import", type=int)
    args = parser.parse_args()
    table_name = os.environ["TABLE"]
    if table_name != "phrasex-staging-serverless":
        parser.error("Expected the PhraseX staging table")
    table = boto3.resource("dynamodb").Table(table_name)
    if args.replay_outbox:
        replay(table,boto3.client("dynamodb"),boto3.client("scheduler"),os.environ,args.execute)
    elif args.activate_import is not None:
        print(args.activate_import, activate_import(table,boto3.client("dynamodb"),args.activate_import,args.execute))
    else:
        print(args.reconcile_post, reconcile(table,boto3.client("kms"),args.reconcile_post,args.execute))
