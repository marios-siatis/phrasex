# Serverless migration: implementation and cutover boundaries

This document is a staging design. The existing Terraform, deployment workflow, database, scheduler, DNS and production traffic remain unchanged. Do not apply a replacement to production until data, publishing and rollback have been verified.

## Domain and routing

The repository configures the existing website distribution with `www.phrasex.com` and the API certificate with `api.phrasex.com`. It does not establish whether `phrasex.com` itself currently redirects, resolves, or has certificate coverage. Before cutover, inspect authoritative DNS, distribution aliases, certificate validation and current behavior for all three names. Preserve the existing website distribution and media bucket. Confirm both `https://phrasex.com` and `https://www.phrasex.com` work with valid certificates; add an apex alias or a separately configured HTTPS redirect only after verifying the existing setup and DNS ownership. Do not create a second distribution claiming an existing CloudFront alias.

Deploy the new HTTP API under a temporary staging hostname. Preserve the API contract, CORS and Instagram OAuth callback before changing `api.phrasex.com`. Record DNS TTLs and routing configuration for rollback. A domain or DNS change alone is not a data rollback.

## Current application surface

`api/PhraseXController.cs` implements registration, login, profile/category preferences, Pexels search, image and text quotes, branding, logo listing, administrative user and Instagram account management, OAuth callbacks, scheduled posts and owned collections. `api/ImageComposer.cs` controls output rendering. `lambda/index.js` queries scheduled PostgreSQL records and publishes to Instagram. These are all migration requirements, including authorization and response shapes; retain and test them before switching traffic.

## Implementation order

1. Inventory the deployed configuration and establish a verified encrypted PostgreSQL backup and restore. Record schema, table counts, media references, deployment versions and scheduler state without recording secrets.
2. Document each controller operation's read, write, uniqueness, sorting and pagination requirements. Implement DynamoDB access using conditional transactions for email and account uniqueness and explicit relationship records. Preserve IDs and password verification. Define a bounded public search index separately from private user data.
3. Create isolated staging infrastructure and API/publisher functions outside a VPC, using separate state and resource names. Do not alter the production Terraform state or existing workflow. Preserve rendering dependencies and media object keys. Measure image rendering against API Gateway and Lambda limits.
4. Create an idempotent, checkpointed migration with dry-run and reconciliation of counts, ownership, relationships, scheduling state and representative records. Encrypt tokens and keep them out of logs and migration reports.
5. Implement one-time Scheduler jobs with a durable outbox, versioned conditional claims, retry and failure handling. Reconcile ambiguous Instagram responses using persisted external identifiers; do not run old and new publishers concurrently.
6. Test on staging, including authentication, CORS, image output, collection ownership, OAuth, schedule changes, duplicate delivery and failure recovery. Confirm a controlled publishing test separately.
7. Establish a write freeze and reversible data reconciliation procedure, migrate the final delta, switch routing, and observe before deciding separately whether to retire legacy resources. Never delete NAT while any existing function still needs it.

The implementation is incomplete until these stages, live-domain verification and recovery testing are complete. The cost estimate is a target, not a spending guarantee.
