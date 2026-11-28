# Serverless staging foundation

This isolated Terraform project defines a staging DynamoDB table, Scheduler group and encrypted failure queue. It does not deploy an API or publisher, migrate data, change DNS, or connect to existing production resources. It is not a working replacement for the existing application.

Use a dedicated remote Terraform state with locking and access controls before deployment. DynamoDB point-in-time recovery has an ongoing cost. Review `terraform plan` and the AWS account before applying. Never use the existing production state for this project.

Implementation and cutover dependencies are documented in `docs/serverless-migration.md`.

`inventory.sql` provides aggregate counts and basic scheduled-post relationship checks without printing records, credentials, or tokens. Run it on a restored snapshot or through a read-only database role with `psql -X -f serverless/inventory.sql`; configure the connection via standard PostgreSQL environment variables or a protected service file. Compare the live schema first: deployments may differ from this repository. It does not export or back up data and does not yet enumerate the EF-managed user/category join tables.

`data/` contains an initial user repository. It stores the existing password hash unchanged and enforces normalized email uniqueness through a DynamoDB transaction. It is not wired into the existing API. Existing emails must be checked for collisions under trimming and invariant lowercasing before any import.

The initial collection repository lists records and image memberships by owner with pagination and uses transactional ownership checks when adding or removing an image. The API must derive the owner from the authenticated identity; the repository is not an authorization boundary by itself. Image existence checks, collection deletion and migration are not implemented yet.

`publisher/state.js` defines preliminary publisher state transitions and can be checked with `node --test serverless/publisher/state.test.js`. It is not yet a publisher: it has no durable conditional writes, scheduler integration, Instagram calls, or reconciliation implementation.

`data/TokenProtector.cs` provides KMS encryption bound to an Instagram account ID through encryption context. It is not connected to an account repository or deployed key policy. KMS request and key charges must be included in the revised estimate before use.
