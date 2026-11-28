# PhraseX serverless migration handover

Updated 28 November 2026. Development takes place on `serverless-staging-migration` in [draft PR 49](https://github.com/marios-siatis/phrasex/pull/49), targeting `dev`. Start from the remote PR head. The older `change-infra-tolower-cost` branch includes unrelated production changes and a Terraform provider binary.

## Start here

Use `git fetch origin` and `git switch serverless-staging-migration` in a clean clone. Read [the acceptance checklist](MILESTONES.md) and [the staging instructions](../serverless/README.md). Keep this file current when changing a data key, an API contract, a deployment prerequisite, or a verification result.

| Area | Implemented in the PR | Verification still needed |
| --- | --- | --- |
| Accounts and profiles | Registration and login using ASP.NET password hashes, unique email reservations, category preferences and live admin checks | Sign in with an imported user; verify role revocation and category selection through React |
| Website and catalogue | Branding reads and admin updates, packaged logos, Pexels search, indexed substring search over migrated image quotes, owner-scoped collections | Compare responses, search ordering, memberships and branding with the source snapshot |
| Instagram | Account registration and listing, account-bound KMS encryption, one-use OAuth state, callback and credential replacement | Staging callback registration, token lifetime and rotation, disconnect behavior and controlled external publishing |
| Scheduling | Versioned post writes and cancellation, stream outbox, dispatcher, one-time schedules, worker claims, container and media ID persistence, failure destinations | Connect admin scheduling routes; reconcile expired claims and ambiguous Graph responses; replay failed intents; verify a single active publisher |
| Migration | Source mapper, conditional inserts, encrypted credentials, field comparison and destination key reconciliation | Representative PostgreSQL restore and DynamoDB rehearsal, source schema compatibility, interruption/restart, measured index size and import cost |
| Infrastructure | Isolated staging Lambda and HTTP API, DynamoDB, KMS, Scheduler, failure queue, alarms and budgets. Manual GitHub staging workflow | Apply and smoke-test in the intended account, confirm alert subscription, measure latency and costs |

## Next engineering tasks

1. Exercise the new studio endpoints with React in staging. Image creation, similarity checks, force-save, CSV import, tags and catalogue indexing now use the staging API. A local rendering test with a fixture photo produced a 1080×1350 JPEG using the packaged font and logo. Verify the CloudFront media URL from Instagram, benchmark synchronous render and indexing time against the HTTP API timeout, and add recovery for partially written index rows and generated objects.
2. Exercise scheduled-post list, create, reschedule and cancellation through React. Creation reserves one active post per quote transactionally. Account and quote deletion now fence new dependent writes and cancel pending references. Test interrupted deletion, replay and concurrent publication before acceptance.
3. Run authenticated tests against staging or DynamoDB Local. Exercise cross-user collection access, admin demotion, schedule edits during delivery, retries, imported passwords and image rendering. Capture results alongside the relevant checklist items.
4. Rehearse restore and rollback using a frozen dataset. Decide how writes accepted after cutover will be exported back to PostgreSQL and test that procedure before switching traffic.

## Reproduce local verification

The [full CI rehearsal](https://github.com/marios-siatis/phrasex/actions/runs/46160702457) passed on commit `03bc8cf`. It exercised PostgreSQL dump and restore, checkpoint replay, rollback of a post-import edit, duplicate publisher delivery, authenticated HTTP requests against DynamoDB Local, JPEG rendering and the React production build.

Run from the repository root with the .NET 8 SDK, Python 3, Node and Terraform. The startup test binds loopback port 5198 and stops the child API process on exit.

```sh
dotnet test serverless/data-tests
dotnet build serverless/api -c Release
python3 serverless/test-startup.py
python3 -m unittest discover -s serverless/migration
PYTHONDONTWRITEBYTECODE=1 python3 -m unittest discover -s serverless/scheduler
node --test serverless/publisher/state.test.js
terraform -chdir=serverless/infra init -backend=false -input=false
terraform -chdir=serverless/infra validate
```

The local Release smoke test verified HTTP health, PNG logo discovery and serving, and anonymous HTTP 401 responses for profiles, collections, admin users and Instagram accounts. Eight .NET data tests, five migration mapping/manifest tests and three publisher state tests passed in development. Terraform validated. These checks use local code and mocked services. End-to-end staging acceptance is open.

## Deployment and cutover

The GitHub environment `staging` exists. Configure its secret `STAGING_DEPLOY_ROLE_ARN` and variables `STAGING_STATE_BUCKET`, `STAGING_API_SECRET_ARN` and `STAGING_ALERT_EMAIL`. The live inventory, encrypted RDS restore, staging measurements and apex DNS remain open. For interrupted studio indexing, inspect `python serverless/migration/recover_studio.py` and replay the listed quote UUID with `--id UUID --execute`.

Run `sh serverless/check-production.sh` after renewing AWS authentication to capture current service revisions, encryption and backup settings, DNS, certificate configuration and HTTPS reachability. Use the actual deployed revisions when rehearsing rollback. The PR CI rehearsal restores a disposable PostgreSQL fixture to a fresh database and imports it twice against simulated AWS services before checking field equality, protected tokens and unexpected destination records.

Use `python serverless/scheduler/recover.py --replay-outbox` to inspect pending intents after stream expiry. For an expired publisher claim, use `--reconcile-post ID`. Supply the staging dispatcher environment for replay, or `TABLE` and `KEY_ARN` for post recovery, with a scoped operations role. Add `--execute` after reviewing the dry run. A PUBLISHED container records a confirmed outcome. Cases without conclusive evidence remain queued for operator review. Recovery uses read-only Graph requests.

Four dispatcher tests passed with simulated AWS services. They exercise late rescheduling, retry after a Scheduler failure, replay of an acknowledged schedule and cancellation of an already removed schedule.

The renewed AWS session verified the production baseline on 28 November 2026: two ECS tasks on revision 5, encrypted PostgreSQL 16.13 with automated backup retention of zero days, an enabled five-minute checker in the production VPC, and an available NAT. The configured media bucket held two current objects totaling 708,046 bytes. The CloudFront certificate and alias cover www only. The authoritative apex nameservers are at domaincontrol.com, and this AWS account has no matching Route 53 zone. The staging state bucket variable is configured with a separate state key. Keep publishing gated while importing and reconciling pending posts.

The synthetic PostgreSQL restore/import rehearsal passed in [Actions](https://github.com/marios-siatis/phrasex/actions/runs/46159888612). It used Moto for DynamoDB and KMS. The last public probes returned HTTP 200 and valid TLS for www and API health. The apex failed DNS resolution. Follow the [cutover and recovery runbook](CUTOVER.md) for production-specific checks and acceptance.

Recovery rehearsal, 28 November: RDS reported the encrypted manual snapshot
`phrasex-rehearsal-20261128` available. A separate private instance of the same
name was requested in eu-west-2 with its own security group. Do not connect the
publisher to this clone. Once available, enable RDS-managed credentials on the
clone only. `serverless/recovery_inventory.py CLONE_ID CLONE_SG TASK_SUBNET`
generates the one-shot Fargate task stack; it does not deploy it. Run the task
with the stack's Client security group and Subnet output, public IP disabled.
Inspect the exit code and aggregate logs before deleting the temporary stack.
Remove the clone and its dedicated SG when recovery checks are finished. Retain
the manual snapshot. Do not delete or modify the production instance.
