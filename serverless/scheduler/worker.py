"""Dispatch versioned DynamoDB stream intents to EventBridge Scheduler."""
import json
import os
from datetime import datetime, timezone


def dispatch(row, scheduler, table, env, now):
    post = int(row["postId"]["N"])
    version = int(row["version"]["N"])
    action = row["action"]["S"]
    if action not in ("upsert", "cancel"):
        raise ValueError("Unknown scheduling action")
    group = env["GROUP"]
    name = f"post-{post}-v{version}"
    if version > 1:
        try:
            scheduler.delete_schedule(GroupName=group, Name=f"post-{post}-v{version-1}")
        except scheduler.exceptions.ResourceNotFoundException:
            pass
    if action == "upsert":
        # A delayed stream retry must still dispatch an overdue post.
        epoch = max((int(row["scheduledAtEpoch"]["N"]) + 999) // 1000, int(now) + 60)
        at = datetime.fromtimestamp(epoch, timezone.utc).strftime("%Y-%m-%dT%H:%M:%S")
        try:
            scheduler.create_schedule(
                GroupName=group, Name=name, ScheduleExpression=f"at({at})",
                ScheduleExpressionTimezone="UTC", FlexibleTimeWindow={"Mode": "OFF"},
                ActionAfterCompletion="DELETE",
                Target={"Arn": env["PUBLISHER_ARN"], "RoleArn": env["TARGET_ROLE"],
                        "Input": json.dumps({"postId": post, "version": version}),
                        "DeadLetterConfig": {"Arn": env["DLQ_ARN"]},
                        "RetryPolicy": {"MaximumRetryAttempts": 3, "MaximumEventAgeInSeconds": 3600}})
        except scheduler.exceptions.ConflictException:
            # Confirm the immutable schedule exists before acknowledging the intent.
            existing = scheduler.get_schedule(GroupName=group, Name=name)
            if (existing["Target"]["Arn"] != env["PUBLISHER_ARN"] or
                    json.loads(existing["Target"]["Input"]) != {"postId": post, "version": version}):
                raise
    table.delete_item(TableName=env["TABLE"], Key={k: row[k] for k in ("pk", "sk")})


def handler(event, context):
    import boto3
    import time
    scheduler = boto3.client("scheduler")
    table = boto3.client("dynamodb")
    for record in event["Records"]:
        row = record["dynamodb"].get("NewImage", {})
        if record["eventName"] == "INSERT" and row.get("pk", {}).get("S") == "OUTBOX#SCHEDULE":
            dispatch(row, scheduler, table, os.environ, time.time())
