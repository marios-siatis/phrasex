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
    args = parser.parse_args()
    table_name = os.environ["TABLE"]
    if table_name != "phrasex-staging-serverless":
        parser.error("Expected the PhraseX staging table")
    table = boto3.resource("dynamodb").Table(table_name)
    if args.replay_outbox:
        replay(table,boto3.client("dynamodb"),boto3.client("scheduler"),os.environ,args.execute)
    else:
        print(args.reconcile_post, reconcile(table,boto3.client("kms"),args.reconcile_post,args.execute))
