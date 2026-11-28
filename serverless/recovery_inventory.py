"""Generate a temporary CloudFormation inventory task for a private RDS rehearsal clone.

Usage: python3 serverless/recovery_inventory.py CLONE_ID CLONE_SG TASK_SUBNET
Outputs a template (no credentials). Does not provision anything.
"""
import json
import re
import subprocess
import sys
from pathlib import Path


def aws(*args):
    return json.loads(subprocess.check_output(
        ["aws", *args, "--region", "eu-west-2", "--output", "json"]))


def template(clone_id, sg, subnet):
    if not re.fullmatch(r"phrasex-rehearsal-[0-9]{8}", clone_id):
        raise ValueError("Expected a dedicated rehearsal clone")
    db = aws("rds", "describe-db-instances", "--db-instance-identifier", clone_id)["DBInstances"][0]
    if (db["DBInstanceStatus"] != "available" or db["PubliclyAccessible"]
            or not db["StorageEncrypted"] or db["Engine"] != "postgres"
            or {"Key": "Purpose", "Value": "MigrationRecovery"} not in db["TagList"]
            or [g["VpcSecurityGroupId"] for g in db["VpcSecurityGroups"]] != [sg]):
        raise ValueError("Unready or unexpected recovery target")
    owners = aws("rds", "describe-db-instances")["DBInstances"]
    if any(x["DBInstanceIdentifier"] != clone_id and any(g["VpcSecurityGroupId"] == sg
           for g in x["VpcSecurityGroups"]) for x in owners):
        raise ValueError("Recovery security group is shared with another database")
    vpc = db["DBSubnetGroup"]["VpcId"]
    placement = aws("ec2", "describe-subnets", "--subnet-ids", subnet)["Subnets"][0]
    if placement["VpcId"] != vpc:
        raise ValueError("Task subnet is outside the restore VPC")
    secret = db["MasterUserSecret"]
    if secret["SecretStatus"] != "active":
        raise ValueError("Enable clone-specific RDS managed credentials first")
    sql = Path(__file__).with_name("inventory.sql").read_text()
    ref = lambda name: {"Ref": name}
    arn = lambda name: {"Fn::GetAtt": [name, "Arn"]}
    def resource(kind, **properties):
        return {"Type": kind, "Properties": properties}
    return {"Resources": {
        "Log": resource("AWS::Logs::LogGroup", RetentionInDays=3),
        "Client": resource("AWS::EC2::SecurityGroup", GroupDescription="Temporary inventory client",
                           VpcId=vpc),
        "AllowInventory": resource("AWS::EC2::SecurityGroupIngress", GroupId=sg,
            SourceSecurityGroupId=ref("Client"), IpProtocol="tcp", FromPort=5432, ToPort=5432),
        "Exec": resource("AWS::IAM::Role", AssumeRolePolicyDocument={"Version": "2012-10-17",
            "Statement": [{"Effect": "Allow", "Principal": {"Service": "ecs-tasks.amazonaws.com"},
                           "Action": "sts:AssumeRole"}]}, Policies=[{"PolicyName": "InventoryExecution",
            "PolicyDocument": {"Version": "2012-10-17", "Statement": [
                {"Effect": "Allow", "Action": "secretsmanager:GetSecretValue", "Resource": secret["SecretArn"]},
                {"Effect": "Allow", "Action": ["logs:CreateLogStream", "logs:PutLogEvents"],
                 "Resource": arn("Log")}]}}]),
        "Task": resource("AWS::ECS::TaskDefinition", Cpu="256", Memory="512", NetworkMode="awsvpc",
            RequiresCompatibilities=["FARGATE"], ExecutionRoleArn=arn("Exec"),
            ContainerDefinitions=[{"Name": "inventory", "Image": "public.ecr.aws/docker/library/postgres@sha256:9d9e487c1bd6413c52ccb3c02f46c8e37fa1e1d1a32a84519eb4e68d0ad1da30",
                "Essential": True, "EntryPoint": ["/bin/sh", "-ec"],
                "Command": ["exec psql -X -w <<'INVENTORY_SQL'\n" + sql + "\nINVENTORY_SQL"],
                "Environment": [{"Name": k, "Value": v} for k, v in {
                    "PGHOST": db["Endpoint"]["Address"], "PGDATABASE": db["DBName"],
                    "PGUSER": db["MasterUsername"], "PGSSLMODE": "require", "PGCONNECT_TIMEOUT": "15",
                    "PGOPTIONS": "-c default_transaction_read_only=on -c statement_timeout=120000"}.items()],
                "Secrets": [{"Name": "PGPASSWORD", "ValueFrom": secret["SecretArn"] + ":password::"}],
                "LogConfiguration": {"LogDriver": "awslogs", "Options": {"awslogs-group": ref("Log"),
                    "awslogs-region": "eu-west-2", "awslogs-stream-prefix": "inventory"}}}])
    }, "Outputs": {"Task": {"Value": ref("Task")}, "Client": {"Value": ref("Client")},
                   "Log": {"Value": ref("Log")}, "Subnet": {"Value": subnet}}}


if __name__ == "__main__":
    print(json.dumps(template(*sys.argv[1:])))
