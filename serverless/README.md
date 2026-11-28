# PhraseX staging

The .NET Lambda API supports membership, preferences and Pexels search. Scheduled-post writes in the data library enqueue versioned Scheduler operations in the same DynamoDB transaction. The stream dispatcher creates one-time schedules, and the publisher reads the saved image and decrypts the account credential at execution. Staging defaults to a closed publishing gate. Failed or ambiguous publications require review of the post, container ID and failure queue before another attempt.

## Deployment

Configure the GitHub staging environment with secret `STAGING_DEPLOY_ROLE_ARN` and variables `STAGING_STATE_BUCKET` and `STAGING_API_SECRET_ARN`. Use a versioned S3 state bucket and a staging Secrets Manager JSON secret containing the `Jwt` configuration object (Key, Issuer, Audience) and the `Pexels` object (ApiKey). Run the Serverless staging workflow manually to review the plan. Select the apply input to deploy staging.

## Data rehearsal

Set the staging variable `STAGING_ALERT_EMAIL` and confirm the SNS subscription delivered to that address. Queue and Lambda alarms use this subscription. Activate the Application cost allocation tag in AWS Billing for the PhraseX monthly budgets. Actual and forecast alerts use thresholds of $1, $5 and $10.

Use a restored PostgreSQL snapshot with a read-only role. Configure its connection through libpq environment variables or a protected service file. In an isolated Python environment install `migration/requirements.txt`. From this directory run

```sh
psql -X -f inventory.sql
python migration/import_data.py dry-run
python migration/import_data.py apply --key-arn "$STAGING_ACCOUNT_KEY_ARN"
python migration/import_data.py verify --key-arn "$STAGING_ACCOUNT_KEY_ARN"
```

For larger snapshots, pass `--checkpoint /private/recovery/import.sqlite` to apply and reuse that file after an interruption. Use a restricted directory outside the repository. It contains key and value digests scoped to the destination table incarnation and KMS key. Keep the restore immutable during import. Verify always reads the complete source and destination independently of checkpoints.

Use the staging credential KMS key and the same AWS region as Terraform. Import retains the source IDs and publication status. Replaying checks existing mapped values before inserting missing rows. Imported posts have no schedule intents until the cutover publisher handover. Verification currently compares source-derived items. Independent destination counts, backup restore and end-to-end reconciliation are tracked in the milestone checklist.
