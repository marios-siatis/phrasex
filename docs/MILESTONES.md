# PhraseX serverless migration milestones

See [HANDOVER.md](HANDOVER.md) for the PR, verification commands, current coverage and next engineering tasks.

Status: in progress. The existing production website and publisher remain authoritative until a verified cutover. An unchecked item is not complete or production-ready.

## 1. Inventory and recovery

- [x] Probe public HTTPS from the development host. www and API health returned 200 with valid TLS. Apex resolution failed on 28 November 2026.
- [x] Restore a synthetic PostgreSQL 16 dump, replay the staging importer, and verify field, key and credential reconciliation in PR CI.

- [ ] Inventory production DNS, certificates, current deployment, resources, schedules, media and data without exposing secrets.
- [ ] Create an encrypted database backup, verify a restore and document rollback.
- [x] Confirm the encrypted manual snapshot `phrasex-rehearsal-20261128` is available in eu-west-2 and initiate its isolated private restore.
- [ ] Validate source schema, row counts, normalized email collisions and broken relationships.

## 2. Data and migration

- [x] Add source mapping and a repeatable import command with conditional writes, encrypted credential handling and per-source-item comparison.
- [x] Detect duplicate mapped keys, orphan relationships, missing and destination-only items during migration verification.
- [x] Reconstruct a fresh PostgreSQL fixture from DynamoDB and reconcile its rows after a post-import profile edit.
- [ ] Repeat the rollback rehearsal on a protected restore of production.

- [ ] Complete DynamoDB repositories, indexes, pagination, ownership checks and transactional uniqueness for every current entity and relationship.
- [ ] Integrate encrypted Instagram credentials with restricted key access and rotation.
- [x] Implement dry run, checkpoint replay, stable source IDs, hash and publication-history preservation, and independent verification in the fixture rehearsal.
- [ ] Test migration using representative restored data and verify counts, ownership, relationships and media references.

## 3. Serverless API

- [x] Connect staging studio submission, CSV import, duplicate detection and media storage. Exercise the shared renderer locally with a packaged logo and font.

- [x] Compile staging HTTP API routes for login, registration, profiles, categories, Pexels search and health.
- [x] Implement branding reads, admin-only branding updates and packaged logo serving.
- [x] Wire authenticated collection list, create, detail, delete and membership operations.
- [x] Implement catalogue search for migrated quotes with newest-first ordering, substring matching, author, tags and creator display name.

- [x] Replace the staging API's PostgreSQL dependencies and startup schema creation with DynamoDB access.
- [ ] Preserve authentication, profiles, categories, search, image composition, branding, collections, user administration and Instagram OAuth.
- [ ] Package and run the API on Lambda with CORS, health checks, limits and appropriate secret access.
- [ ] Verify existing API contracts, security boundaries, image rendering and frontend behavior.

## 4. Scheduled publishing

- [x] Test the dispatcher with simulated overdue schedules, repeated delivery, Scheduler failure and cancellation.

- [x] Implement versioned create, reschedule and cancellation transactions and a DynamoDB Streams dispatcher for one-time schedules.
- [x] Validate staging Terraform for dispatch, Lambda invocation, encrypted account access and failure destinations.
- [ ] Exercise the deployed dispatcher, publisher and recovery path using a restored staging dataset.

- [x] Implement durable outbox and one-time Scheduler creation, rescheduling and cancellation.
- [x] Implement publisher claims, saved-image resolution, Instagram container and publication tracking, bounded retries and failure queue.
- [x] Exercise ambiguous responses and expired claims in simulated Graph recovery tests. Confirmed containers record the remote outcome.
- [ ] Test duplicate deliveries, concurrent edits, partial failures, retry and recovery; coordinate any real publication separately.

## 5. Staging infrastructure and deployment

- [x] Add manual staging workflow with OIDC, isolated locked state, package build, saved plan and optional apply.
- [x] Create the GitHub staging environment and configure its versioned state bucket. The deployment role, configuration secret ARN and alert recipient remain outstanding.

- [ ] Provision isolated Lambda, HTTP API, DynamoDB, Scheduler, SQS, IAM, encryption, logging, alerting and budgets in Terraform.
- [ ] Build staging deployment automation, secure state and secrets, and validate plans without changing production resources.
- [ ] Measure cold starts, rendering, storage and estimated cost.

## 6. Cutover and delivery

- [x] Publish a staging branch and draft PR 49 against dev and provide a [cutover runbook](CUTOVER.md).

- [ ] Verify staging against all retained features, restored data and recovery procedures.
- [ ] Verify current `phrasex.com`, `www.phrasex.com`, `api.phrasex.com`, DNS and certificates; preserve valid public routing.
- [ ] Document and rehearse write freeze, final delta, publisher gate, cutover and rollback with data reconciliation.
- [ ] Open a branch and PR with verified code and an accurate description; review before production deployment.
- [ ] After explicit production retirement decision and acceptance, retire only verified unused legacy resources and check actual costs.
