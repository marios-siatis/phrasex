# Staging acceptance and production handover

## Current public routes

On 28 November 2026, HTTPS requests to `https://www.phrasex.com` and `https://api.phrasex.com/health` returned 200 with successful certificate verification. The same host could not resolve `phrasex.com`. Record the authoritative NS, A, AAAA and any alias/redirect service at the DNS owner. Cover the apex with a validated certificate and HTTPS redirect to www or an alias on the existing distribution. Verify the result from two independent resolvers before moving API traffic.

## Before the freeze

1. Record the ECS task definition revision, frontend release, CloudFront distribution config/ETag, DNS record values and TTL, checker target and trigger state. Run `serverless/check-production.sh`. Keep private recovery artifacts in restricted storage.
2. Create a manual RDS snapshot in the production account. Verify its status and encryption. If the source is unencrypted, create an encrypted copy using the approved recovery KMS key. Restore that copy to a distinct, private rehearsal instance with a separate identifier, subnet group and restricted security group. Confirm the restored engine accepts read-only queries and run the inventory SQL. Record timestamps, snapshot ID, restored instance ID and observed restore time.
3. Run dry-run, apply, replay and verify against that restore and a dedicated staging table. Resolve discrepancies before proceeding. Exercise representative existing users, collection access, admin authorization, Instagram authorization, quote rendering, CSV duplicates and tag/search results. Validate newly rendered images through their HTTPS media URLs. Record P50/P95 cold start, render duration, output size and index writes.
4. Run a controlled scheduler rehearsal with staging credentials. Include create, edit, cancel, duplicate delivery, Lambda failure after container creation and reconciliation. Confirm the new publisher gate is closed again following the test. Production publishing requires an agreed test account and a separate controlled publication.
5. Rehearse reversal on restored data. Verify how every write allowed after the routing switch is brought back into SQL, including new users/hashes, preferences, rendered media, collections and post outcomes. Keep both systems write-frozen while testing a routing-only rollback. Opening writes on DynamoDB requires a verified reverse-data procedure.

## Freeze and routing

1. Announce the maintenance window. Gate writes, disable the checker trigger and drain existing invocations. Record in-flight posts and external IDs and reconcile ambiguous results before creating schedules. Keep the replacement publisher gated.
2. Take the final recovery point, import the frozen data and compare manifests. The existing importer targets the staging table. Prepare and review environment-specific production state and resource names before applying any production migration.
3. Point the API custom domain at the accepted HTTP API using validated regional ACM coverage. Preserve the website and media origins. Verify both website hostnames, API health, login, CORS, rendered images and collection ownership while writes remain frozen.
4. Reconcile pending, overdue, published and uncertain posts individually against the freeze inventory. Activate schedules once and verify there is exactly one enabled publisher before reopening writes.
5. Observe both application and billing metrics for 48–72 hours. Maintain an operator and a deadline for the overlap. On rollback, freeze both sides, drain publishing, reconcile remote outcomes, restore SQL-side writes and confirm the legacy API reflects them before restoring traffic and the checker.

## Retirement decision

### Commands for the data handover

During a write and publishing freeze, create a fresh, schema-only SQL restore named with the suffix `_rollback`. Configure PG* to point to this private empty target and the AWS CLI environment for staging. Run `python serverless/migration/reverse.py --database "$PGDATABASE" --key-arn "$STAGING_ACCOUNT_KEY_ARN"`. The tool aborts on nonempty SQL tables, incomplete deletions or uncertain post states. Review counts, ownership, password verification and publication evidence on that target before routing. Size the operations host to hold a copy of the table metadata during reconstruction. Retain the original encrypted snapshot.

After read-only acceptance and disabling and draining the old checker, review each imported pending post against Instagram history. Run `python serverless/scheduler/recover.py --activate-import ID` and repeat with `--execute` only for a confirmed pending post. The activation flag and outbox item commit together. Closing the API and publisher gates remains necessary when reversing a live cutover.

Require an accepted restore rehearsal, a verified data rollback, working apex and www HTTPS, one active publisher, approved reconciliation results and explicit sign-off. Review a saved Terraform plan for changes to shared resources. Verify every remaining route-table consumer before NAT removal. Retain the final encrypted backup and assign its retention review. Compare cost and usage after 24–72 hours and one full billing month.
