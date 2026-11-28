"""Publish a saved image after claiming its scheduled version."""
import json
import os
import time
from urllib.parse import urlencode, urljoin, urlsplit
from urllib.request import Request, urlopen


def graph(path, fields):
    request = Request("https://graph.instagram.com/" + os.environ["GRAPH_VERSION"] + "/" + path,
                      data=urlencode(fields).encode(), method="POST")
    with urlopen(request, timeout=15) as response:
        return json.load(response)["id"]


def handler(event, context):
    import boto3
    if os.environ.get("PUBLISH_ENABLED") != "true":
        raise RuntimeError("Publishing gate is closed")
    table = boto3.resource("dynamodb").Table(os.environ["TABLE"])
    key = {"pk": f"POST#{int(event['postId'])}", "sk": "META"}
    claim = context.aws_request_id
    now = int(time.time() * 1000)
    try:
        post = table.update_item(
            Key=key, ConditionExpression=("#s=:pending AND #v=:v AND scheduledAtEpoch<=:now AND "
                                          "(attribute_not_exists(imported) OR activated=:yes OR #v>:one)"),
            UpdateExpression="SET #s=:claimed, claimId=:c, leaseUntilEpoch=:expiry",
            ExpressionAttributeNames={"#s": "status", "#v": "version"},
            ExpressionAttributeValues={":pending": "pending", ":v": int(event["version"]), ":now": now,
                                       ":claimed": "claimed", ":c": claim, ":expiry": now + 120000,
                                       ":yes": True, ":one": 1},
            ReturnValues="ALL_NEW")["Attributes"]
    except table.meta.client.exceptions.ConditionalCheckFailedException:
        current = table.get_item(Key=key, ConsistentRead=True).get("Item", {})
        if current.get("imported") and current.get("version") == 1 and not current.get("activated"):
            return
        if current.get("version") == event["version"] and current.get("status") in (
                "claimed", "container_created", "needs_reconciliation", "pending"):
            raise RuntimeError("Scheduled publication requires recovery") from None
        return

    def get(pk, sk):
        return table.get_item(Key={"pk": pk, "sk": sk}, ConsistentRead=True)["Item"]

    def transition(old, new, field, value):
        table.update_item(Key=key, ConditionExpression="#s=:old AND claimId=:c",
                          UpdateExpression="SET #s=:new, #field=:value",
                          ExpressionAttributeNames={"#s": "status", "#field": field},
                          ExpressionAttributeValues={":old": old, ":new": new, ":value": value, ":c": claim})

    status = "claimed"
    try:
        account_id = str(post["instagramAccountId"])
        account = get("INSTAGRAM#" + account_id, "META")
        credential = get("INSTAGRAM#" + account_id, "CREDENTIALS")
        token = boto3.client("kms").decrypt(KeyId=os.environ["KEY_ARN"],
            CiphertextBlob=bytes(credential["accessToken"]), EncryptionContext={
                "Application": "PhraseX", "Purpose": "InstagramCredential", "AccountId": account_id
            })["Plaintext"].decode()
        quote = get("QUOTE#" + post["quoteImageId"], "META")
        image = urljoin(os.environ["MEDIA_URL"], quote["finalImageUrl"])
        if urlsplit(image).scheme != "https":
            raise ValueError("Rendered image requires HTTPS")
        user = str(int(account["instagramUserId"]))
        caption = quote["quote"] + (" - " + quote["author"] if quote.get("author") else "")
        container = graph(user + "/media", {"access_token": token, "image_url": image,
            "caption": caption + " #phrasex #imagequotes #quoteoftheday #quotestoliveby"})
        transition(status, "container_created", "containerId", container)
        status = "container_created"
        media = graph(user + "/media_publish", {"access_token": token, "creation_id": container})
        transition(status, "published", "mediaId", media)
    except Exception:
        transition(status, "needs_reconciliation", "failedAtEpoch", int(time.time() * 1000))
        raise RuntimeError("Publication requires reconciliation") from None
