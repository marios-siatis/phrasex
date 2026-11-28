"""Run against a disposable PostgreSQL fixture and in-process Moto services."""
import os
from pathlib import Path
import subprocess
import sys
from unittest.mock import patch
import boto3
from moto import mock_aws
import import_data
from reverse import rebuild
from types import SimpleNamespace


def run(mode, key, *extra):
    with patch.object(sys, "argv", ["import_data.py", mode, "--key-arn", key, *extra]):
        import_data.main()


def main():
    if os.environ.get("PGDATABASE") != "phrasex_ci_restore":
        raise RuntimeError("Expected the disposable phrasex_ci_restore database")
    with mock_aws():
        db = boto3.resource("dynamodb")
        table = db.create_table(TableName="phrasex-staging-serverless", BillingMode="PAY_PER_REQUEST",
            KeySchema=[{"AttributeName":"pk","KeyType":"HASH"},{"AttributeName":"sk","KeyType":"RANGE"}],
            AttributeDefinitions=[{"AttributeName":k,"AttributeType":"S"} for k in ("pk","sk")])
        key = boto3.client("kms").create_key()["KeyMetadata"]["Arn"]
        run("dry-run", key)
        import tempfile
        with tempfile.TemporaryDirectory() as scratch:
            checkpoint = os.path.join(scratch,"checkpoint.sqlite")
            run("apply", key, "--checkpoint",checkpoint)
            run("apply", key, "--checkpoint",checkpoint)
        run("verify", key)
        credentials = table.get_item(Key={"pk":"INSTAGRAM#1","sk":"CREDENTIALS"})["Item"]
        assert bytes(credentials["accessToken"]) != b"fake-access"
        assert table.get_item(Key={"pk":"POST#2","sk":"META"})["Item"]["mediaId"] == "remote-id"
        import psycopg
        user_key = {"pk":"USER#00000000-0000-0000-0000-000000000001","sk":"PROFILE"}
        table.update_item(Key=user_key,UpdateExpression="SET displayName=:n",ExpressionAttributeValues={":n":"Edited after cutover"})
        with psycopg.connect(dbname="phrasex_ci_rollback") as rollback:
            rebuild(table,boto3.client("kms"),key,rollback,"phrasex_ci_rollback")
            assert rollback.execute('SELECT "DisplayName" FROM "Users"').fetchone()[0] == "Edited after cutover"
            assert rollback.execute("SELECT accesstoken FROM instagramaccounts").fetchone()[0] == "fake-access"
            # Explicitly restored IDs must not collide with the next SQL write.
            from psycopg import sql
            for name in ("categories", "tags", "textquotes", "instagramaccounts", "scheduledposts"):
                maximum, following = rollback.execute(sql.SQL(
                    "SELECT max(id), nextval(pg_get_serial_sequence(%s,'id')) FROM {}"
                ).format(sql.Identifier(name)), (name,)).fetchone()
                assert following == maximum + 1, f"Sequence not restored for {name}"
        with patch.dict(os.environ, PGDATABASE="phrasex_ci_rollback"):
            run("verify",key)
        table.update_item(Key=user_key,UpdateExpression="SET displayName=:n",ExpressionAttributeValues={":n":"Fixture"})
        table.put_item(Item={"pk":"UNEXPECTED","sk":"META"})
        try:
            run("verify", key)
        except ValueError as exc:
            assert str(exc) == "Unexpected destination record"
        else:
            raise AssertionError("Verification accepted an extra record")
        # Exercise the deployed handler code with AWS data from the import.
        # The only external publishing boundary is replaced by a fake Graph API.
        sys.path.insert(0,str(Path(__file__).resolve().parents[1]/"scheduler"))
        import publish
        from recover import activate_import
        event = {"postId":1,"version":1}
        context = SimpleNamespace(aws_request_id="rehearsal-claim")
        with patch.dict(os.environ,TABLE=table.name,PUBLISH_ENABLED="true",KEY_ARN=key,MEDIA_URL="https://example.test/"):
            with patch.object(publish,"graph") as graph:
                publish.handler(event,context)
                graph.assert_not_called()
            client = boto3.client("dynamodb")
            assert activate_import(table,client,1,False) == "eligible"
            assert activate_import(table,client,1,True) == "enqueued"
            try:
                activate_import(table,client,1,True)
            except ValueError:
                pass
            else:
                raise AssertionError("Duplicate activation succeeded")
            with patch.object(publish,"graph",side_effect=["container123","media456"]) as graph:
                publish.handler(event,context)
                publish.handler(event,context)
                assert graph.call_count==2
                assert graph.call_args_list[0].args[1]["image_url"]=="https://example.test/rendered"
            postkey={"pk":"POST#1","sk":"META"}
            saved=table.get_item(Key=postkey)["Item"]
            assert saved["containerId"]=="container123" and saved["mediaId"]=="media456"
            # Simulate an uncertain remote response on an independent pending job.
            retry=dict(saved,pk="POST#3",status="pending")
            for field in ("containerId","mediaId","claimId","leaseUntilEpoch"):
                retry.pop(field,None)
            table.put_item(Item=retry)
            with patch.object(publish,"graph",side_effect=["container789",TimeoutError()]) as graph:
                for attempt in range(2):
                    try:
                        publish.handler({"postId":3,"version":1},context)
                    except RuntimeError:
                        pass
                    else:
                        raise AssertionError("Expected reconciliation")
                assert graph.call_count==2
            uncertain=table.get_item(Key={"pk":"POST#3","sk":"META"})["Item"]
            assert uncertain["status"]=="needs_reconciliation" and uncertain["containerId"]=="container789"


if __name__ == "__main__":
    main()
