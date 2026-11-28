"""Exercise React-facing HTTP contracts against DynamoDB Local in PR CI."""
import json
import os
from pathlib import Path
import secrets
import subprocess
import time
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
import uuid
import boto3

endpoint = "http://127.0.0.1:8000"
db = boto3.resource("dynamodb",region_name="eu-west-2",endpoint_url=endpoint,
                    aws_access_key_id="fixture",aws_secret_access_key="fixture")
table_name = "phrasex-contract-" + uuid.uuid4().hex
table = db.create_table(TableName=table_name,BillingMode="PAY_PER_REQUEST",
    AttributeDefinitions=[dict(AttributeName=k,AttributeType="S") for k in ("pk","sk","indexPk","indexSk")],
    KeySchema=[dict(AttributeName="pk",KeyType="HASH"),dict(AttributeName="sk",KeyType="RANGE")],
    GlobalSecondaryIndexes=[dict(IndexName="directory",Projection=dict(ProjectionType="KEYS_ONLY"),KeySchema=[
        dict(AttributeName="indexPk",KeyType="HASH"),dict(AttributeName="indexSk",KeyType="RANGE")])])
table.wait_until_exists()
base = "http://127.0.0.1:5199"


def call(method, path, token=None, body=None, expect=200):
    headers = {"Content-Type":"application/json"}
    if token:
        headers["Authorization"] = "Bearer "+token
    req = Request(base+path, method=method, headers=headers, data=json.dumps(body).encode() if body is not None else None)
    try:
        response = urlopen(req,timeout=20)
    except HTTPError as exc:
        response = exc
    with response:
        assert response.status == expect, (method,path,response.status,expect)
        raw = response.read()
        return json.loads(raw) if raw and expect < 400 else None


def contracts():
    def register(email):
        return call("POST","/api/auth/register",body=dict(email=email,password="fixture-test-password",displayName="Fixture"))
    admin = register("admin@example.test")
    member = register("member@example.test")
    call("GET","/api/admin/users",member["token"],expect=403)
    table.update_item(Key={"pk":"USER#"+admin["user"]["id"],"sk":"PROFILE"},
                      UpdateExpression="SET isAdmin=:role",ExpressionAttributeValues={":role":True})
    token=call("POST","/api/auth/login",body=dict(email="ADMIN@example.test",password="fixture-test-password"))["token"]
    table.put_item(Item=dict(pk="CATEGORIES",sk="CATEGORY#0000000001",name="Love"))
    updated=call("PUT","/api/profile",member["token"],dict(displayName="Updated",categoryIds=[1,99,1]))
    assert updated["categoryIds"] == [1]
    brand=dict(title="Staging",description="Test fixture",logoName="phrasex.png")
    assert call("PUT","/api/branding",token,brand) == call("GET","/api/branding") == brand
    quote=str(uuid.uuid4())
    table.put_item(Item=dict(pk="QUOTE#"+quote,sk="META",quote="Love",author="Writer",category="Love",
        finalImageUrl="https://example.test/rendered.jpg",createdById=admin["user"]["id"],createdAt="2026-01-01T00:00:00Z"))
    table.put_item(Item=dict(pk="CATALOG#GRAM#ove",sk="time#"+quote,quoteId=quote))
    assert call("GET","/api/quotes?q=Ove")[0]["finalImageUrl"].endswith("rendered.jpg")
    collection=call("POST","/api/collections",member["token"],dict(name="Saved"),201)["id"]
    url="/api/collections/"+collection
    call("GET",url,token,expect=404)
    for _ in range(2):
        call("POST",url+"/items",member["token"],dict(quoteImageId=quote),204)
    assert call("GET",url,member["token"])["collection"]["itemCount"]==1
    call("DELETE",url,member["token"],expect=204)
    call("GET",url,member["token"],expect=404)
    table.put_item(Item=dict(pk="INSTAGRAM#1",sk="META",displayName="Fixture"))
    schedule=dict(quoteImageId=quote,instagramAccountId=1,scheduledAt="2027-01-01T12:00:00Z")
    created=call("POST","/api/admin/scheduledposts",token,schedule,201)
    call("POST","/api/admin/scheduledposts",token,schedule,204)
    call("DELETE","/api/admin/scheduledposts/"+str(created["id"]),token,expect=204)
    post=table.get_item(Key=dict(pk="POST#"+str(created["id"]),sk="META"),ConsistentRead=True)["Item"]
    assert post["version"]==3 and post["status"]=="cancelled"


if __name__=="__main__":
    project=Path(__file__).resolve().parent/"api"
    env=dict(os.environ,TABLE=table_name,Jwt__Key=secrets.token_hex(32),ASPNETCORE_URLS=base,
             ASPNETCORE_ENVIRONMENT="Development",DynamoLocalUrl=endpoint)
    proc=subprocess.Popen(["dotnet","bin/Release/net8.0/PhraseX.Staging.Api.dll"],cwd=project,env=env)
    try:
        for _ in range(60):
            try:
                call("GET","/health")
                break
            except URLError:
                time.sleep(.25)
        contracts()
    finally:
        proc.terminate()
        proc.wait(timeout=15)
        table.delete()
