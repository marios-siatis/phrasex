import unittest
from unittest.mock import patch

import recovery_inventory as inventory


class InventoryIsolation(unittest.TestCase):
    ident = "phrasex-rehearsal-20261128"

    def instance(self):
        return dict(DBInstanceIdentifier=self.ident, DBInstanceStatus="available", PubliclyAccessible=False,
                    StorageEncrypted=True, Engine="postgres", TagList=[{"Key":"Purpose","Value":"MigrationRecovery"}],
                    VpcSecurityGroups=[{"VpcSecurityGroupId":"sg-clone"}], DBSubnetGroup={"VpcId":"vpc-test"},
                    Endpoint={"Address":"clone.invalid"}, MasterUserSecret={"SecretArn":"arn:test","SecretStatus":"active"},
                    DBName="phrasex", MasterUsername="fixture")

    def build(self, target, owners):
        with patch.object(inventory, "aws", side_effect=[
                {"DBInstances":[target]}, {"DBInstances":owners}, {"Subnets":[{"VpcId":"vpc-test"}]}]):
            return inventory.template(self.ident, "sg-clone", "subnet-test")

    def test_refuses_production_name_before_aws_calls(self):
        with patch.object(inventory, "aws") as aws, self.assertRaises(ValueError):
            inventory.template("phrasex-prod-postgres","sg-clone","subnet-test")
        aws.assert_not_called()

    def test_refuses_shared_database_group(self):
        db = self.instance()
        with self.assertRaisesRegex(ValueError, "shared"):
            self.build(db, [db, dict(db, DBInstanceIdentifier="prod")])

    def test_no_application_role_and_no_credential_in_command(self):
        db = self.instance()
        task = self.build(db,[db])["Resources"]["Task"]["Properties"]
        self.assertNotIn("TaskRoleArn", task)
        container = task["ContainerDefinitions"][0]
        self.assertEqual(container["Secrets"], [{"Name":"PGPASSWORD","ValueFrom":"arn:test:password::"}])
        self.assertIn("BEGIN TRANSACTION READ ONLY", container["Command"][0])
        self.assertNotIn("PGPASSWORD", container["Command"][0])
