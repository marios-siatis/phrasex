"""Run against a disposable PostgreSQL fixture and in-process Moto services."""
import os
from pathlib import Path
import subprocess
import sys
from unittest.mock import patch
import boto3
from moto import mock_aws
import import_data


def run(mode, key):
    with patch.object(sys, "argv", ["import_data.py", mode, "--key-arn", key]):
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
        run("apply", key)
        run("apply", key)
        run("verify", key)
        credentials = table.get_item(Key={"pk":"INSTAGRAM#1","sk":"CREDENTIALS"})["Item"]
        assert bytes(credentials["accessToken"]) != b"fake-access"
        assert table.get_item(Key={"pk":"POST#2","sk":"META"})["Item"]["mediaId"] == "remote-id"
        table.put_item(Item={"pk":"UNEXPECTED","sk":"META"})
        try:
            run("verify", key)
        except ValueError as exc:
            assert str(exc) == "Unexpected destination record"
        else:
            raise AssertionError("Verification accepted an extra record")


if __name__ == "__main__":
    main()
