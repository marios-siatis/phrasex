"""Import a restored PhraseX PostgreSQL snapshot into the isolated staging table.

Set PG* connection settings and AWS_REGION in the environment. The default mode
checks source mappings. Apply performs conditional inserts. Verify compares
every mapped source field against its stored value, including protected tokens.
"""
import argparse
import hashlib
import json
import os
import sqlite3
from datetime import timezone
from decimal import Decimal


def utc(value):
    value = value if value.tzinfo else value.replace(tzinfo=timezone.utc)
    return value.astimezone(timezone.utc)


def encode(value):
    if hasattr(value, "tzinfo"):
        return utc(value).isoformat()
    if isinstance(value, (bool, int, str, Decimal)) or value is None:
        return value
    return str(value)


def item(pk, sk, **fields):
    return dict(pk=pk, sk=sk, **{k: encode(v) for k, v in fields.items()})


def records(kind, row, preferences, credentials):
    r = {k.lower(): v for k, v in row.items()}
    ident = r.get("id")
    if kind == "users":
        email = r["email"].strip().lower()
        profile = item(f"USER#{ident}", "PROFILE", email=email, displayName=r["displayname"],
                       passwordHash=r["passwordhash"], isAdmin=r["isadmin"])
        profile["categoryIds"] = sorted(preferences.get(ident, []))
        profile.update(indexPk="USER_DIRECTORY", indexSk=email)
        yield profile
        yield item("EMAIL#" + email, "USER", userId=ident)
    elif kind == "categories":
        yield item("CATEGORIES", f"CATEGORY#{ident:010}", name=r["name"])
    elif kind == "collections":
        yield item(f"USER#{r['createdbyid']}", f"COLLECTION#{ident}", name=r["name"], createdAt=r["createdat"])
    elif kind == "collectionquoteimages":
        owner_key = f"USER#{r['owner']}#COLLECTION#{r['collectionsid']}"
        yield item(owner_key, f"IMAGE#{r['quoteimagesid']}", indexPk=f"MEMBERSHIPS#{r['quoteimagesid']}", indexSk=owner_key)
    elif kind == "quoteimagetags":
        yield item(f"QUOTE#{r['quoteimagesid']}", f"TAG#{r['tagsid']}")
        yield item(f"TAG#{r['tagsid']}", f"QUOTE#{r['quoteimagesid']}")
    elif kind == "instagramaccounts":
        yield item(f"INSTAGRAM#{ident}", "META", instagramUserId=r["instagramuserid"], displayName=r["displayname"], createdAt=r["createdat"],
                   indexPk="INSTAGRAM_DIRECTORY", indexSk=r["displayname"] or r["instagramuserid"])
        yield item(f"INSTAGRAM_USER#{r['instagramuserid']}", "ACCOUNT", accountId=ident)
        yield credentials(ident, r)
    elif kind == "scheduledposts":
        yield item(f"QUOTE#{r['quoteimageid']}", f"POST#{ident}")
        yield item(f"INSTAGRAM#{r['instagramaccountid']}", f"POST#{ident}")
        if not r["posted"]:
            yield item(f"ACTIVE#{r['quoteimageid']}", "POST", postId=ident)
        yield item(f"POST#{ident}", "META", version=1, imported=True, indexPk="POST_DIRECTORY", indexSk=f"POST#{ident}", status="published" if r["posted"] else "pending",
                   scheduledAtEpoch=int(utc(r["scheduledat"]).timestamp()*1000), createdAt=r["createdat"],
                   instagramAccountId=r["instagramaccountid"], quoteImageId=r["quoteimageid"], mediaId=r["instagrammediaid"])
    elif kind == "quoteimages":
        yield item(f"QUOTE#{ident}", "META", quote=r["quote"], author=r["author"], category=r["category"],
                   sourceImageUrl=r["sourceimageurl"], finalImageUrl=r["finalimageurl"], attribution=r["attribution"],
                   logoName=r["logoname"], createdAt=r["createdat"], createdById=r["createdbyid"])
        # Keep index rows small. Exact substring filtering runs on the public
        # quote fields after a query for the first three characters.
        prefixes = {"ALL"}
        for field in ("quote", "author", "category"):
            value = r[field].lower()
            prefixes.update("GRAM#" + value[i:i+width] for width in (1, 2, 3)
                            for i in range(len(value)-width+1))
        stamp = utc(r["createdat"]).strftime("%Y%m%d%H%M%S%f")
        for prefix in sorted(prefixes):
            yield item("CATALOG#" + prefix, stamp + "#" + str(ident), quoteId=ident)
    elif kind in ("tags", "sitebrandings", "textquotes"):
        yield item(kind.upper(), str(ident), **{k:v for k,v in r.items() if k != "id"})
    else:
        raise ValueError("Unsupported source table")


class Manifest:
    """Temporary disk-backed inventory of key digests for a single frozen snapshot."""

    def __init__(self):
        self.db = sqlite3.connect("")
        self.db.executescript("CREATE TABLE keys (id BLOB PRIMARY KEY); CREATE TABLE refs (id BLOB PRIMARY KEY);")

    @staticmethod
    def digest(pk, sk):
        return hashlib.sha256((pk + "\0" + sk).encode()).digest()

    def add(self, pk, sk):
        try:
            self.db.execute("INSERT INTO keys VALUES (?)", (self.digest(pk, sk),))
        except sqlite3.IntegrityError:
            raise ValueError("Source rows map to the same destination key") from None

    def reference(self, pk, sk):
        self.db.execute("INSERT OR IGNORE INTO refs VALUES (?)", (self.digest(pk, sk),))

    def check_links(self):
        missing = self.db.execute("SELECT count(*) FROM refs LEFT JOIN keys USING(id) WHERE keys.id IS NULL").fetchone()[0]
        if missing:
            raise ValueError(f"{missing} referenced records are missing")

    def reconcile(self, table):
        options = dict(ConsistentRead=True, ProjectionExpression="pk, sk")
        while True:
            page = table.scan(**options)
            for key in page["Items"]:
                removed = self.db.execute("DELETE FROM keys WHERE id=?", (self.digest(key["pk"], key["sk"]),))
                if removed.rowcount != 1:
                    raise ValueError("Unexpected destination record")
            if not page.get("LastEvaluatedKey"):
                break
            options["ExclusiveStartKey"] = page["LastEvaluatedKey"]
        if self.db.execute("SELECT 1 FROM keys LIMIT 1").fetchone():
            raise ValueError("Missing destination record")


def main():
    import boto3
    import psycopg
    from psycopg.rows import dict_row
    from psycopg import sql
    parser = argparse.ArgumentParser()
    parser.add_argument("mode", choices=["dry-run", "apply", "verify"])
    parser.add_argument("--key-arn")
    parser.add_argument("--checkpoint", help="Local resume file for an immutable source snapshot and isolated staging table")
    args = parser.parse_args()
    live = args.mode != "dry-run"
    if live and not args.key_arn:
        parser.error("--key-arn is required for apply or verify")
    table = boto3.resource("dynamodb").Table("phrasex-staging-serverless") if live else None
    kms = boto3.client("kms") if live else None
    manifest = Manifest()
    checkpoint = None
    if args.checkpoint:
        if args.mode != "apply":
            parser.error("Checkpoints are used only during apply")
        descriptor = os.open(args.checkpoint, os.O_RDWR | os.O_CREAT, 0o600)
        os.close(descriptor)
        checkpoint = sqlite3.connect(args.checkpoint)
        checkpoint.execute("CREATE TABLE IF NOT EXISTS completed (key BLOB PRIMARY KEY, value BLOB)")
        checkpoint.execute("CREATE TABLE IF NOT EXISTS target (id TEXT PRIMARY KEY)")
        identity = f"{table.table_arn}:{table.creation_date_time.isoformat()}:{args.key_arn}"
        previous = checkpoint.execute("SELECT id FROM target").fetchone()
        if previous and previous[0] != identity:
            raise ValueError("Checkpoint belongs to a different staging table or KMS key")
        checkpoint.execute("INSERT OR IGNORE INTO target VALUES (?)",(identity,))
        checkpoint.commit()

    def credentials(ident, r):
        result = item(f"INSTAGRAM#{ident}", "CREDENTIALS")
        ctx = dict(Application="PhraseX", Purpose="InstagramCredential", AccountId=str(ident))
        existing = table.get_item(Key=result, ConsistentRead=True).get("Item") if live else None
        for field in ("accessToken", "refreshToken"):
            token = r[field.lower()]
            if not token:
                if field == "accessToken":
                    raise ValueError("Missing access credential")
                continue
            if existing and field in existing:
                blob = bytes(existing[field])
                if kms.decrypt(KeyId=args.key_arn, CiphertextBlob=blob, EncryptionContext=ctx)["Plaintext"] != token.encode():
                    raise ValueError("Credential mismatch")
                result[field] = blob
            elif args.mode == "apply":
                result[field] = kms.encrypt(KeyId=args.key_arn, Plaintext=token.encode(), EncryptionContext=ctx)["CiphertextBlob"]
            elif args.mode == "verify":
                raise ValueError("Missing destination credential")
        return result

    with psycopg.connect(row_factory=dict_row) as conn:
        conn.execute("SET TRANSACTION ISOLATION LEVEL REPEATABLE READ READ ONLY")
        names = {r["table_name"].lower():r["table_name"] for r in conn.execute(
            "SELECT table_name FROM information_schema.tables WHERE table_schema='public'")}
        preferences = {}
        for row in conn.execute(sql.SQL("SELECT * FROM public.{}").format(sql.Identifier(names["appusercategory"]))):
            row = {k.lower():v for k,v in row.items()}
            preferences.setdefault(row["appuserid"], []).append(row["categoriesid"])
            manifest.reference(f"USER#{row['appuserid']}", "PROFILE")
            manifest.reference("CATEGORIES", f"CATEGORY#{row['categoriesid']:010}")
        for kind in ("users","categories","tags","quoteimages","textquotes","sitebrandings","instagramaccounts",
                     "scheduledposts","quoteimagetags","collections","collectionquoteimages"):
            query = sql.SQL("SELECT * FROM public.{}").format(sql.Identifier(names[kind]))
            if kind == "collectionquoteimages":
                query = sql.SQL("SELECT r.*, c.createdbyid AS owner FROM public.collectionquoteimages r LEFT JOIN public.collections c ON c.id=r.collectionsid")
            count = 0
            with conn.cursor(name="source_rows") as cursor:
                cursor.execute(query)
                for row in cursor:
                    if kind == "collectionquoteimages" and row["owner"] is None:
                        raise ValueError("Orphan collection membership")
                    fields = {k.lower(): v for k,v in row.items()}
                    if kind in ("collections", "quoteimages"):
                        manifest.reference(f"USER#{fields['createdbyid']}", "PROFILE")
                    if kind in ("collectionquoteimages", "quoteimagetags"):
                        manifest.reference(f"QUOTE#{fields['quoteimagesid']}", "META")
                    if kind == "quoteimagetags":
                        manifest.reference("TAGS", str(fields["tagsid"]))
                    if kind == "scheduledposts":
                        manifest.reference(f"QUOTE#{fields['quoteimageid']}", "META")
                        manifest.reference(f"INSTAGRAM#{fields['instagramaccountid']}", "META")
                    for record in records(kind, row, preferences, credentials):
                        key = {f:record[f] for f in ("pk","sk")}
                        manifest.add(**key)
                        if live:
                            track = checkpoint is not None and key["sk"] != "CREDENTIALS"
                            if track:
                                digest = hashlib.sha256(json.dumps(record, sort_keys=True,default=str).encode()).digest()
                                key_digest = Manifest.digest(**key)
                                done = checkpoint.execute("SELECT value FROM completed WHERE key=?",(key_digest,)).fetchone()
                                if done:
                                    if done[0] != digest:
                                        raise ValueError("Source changed since checkpoint")
                                    continue
                            existing = table.get_item(Key=key, ConsistentRead=True).get("Item")
                            if existing is None and args.mode == "apply":
                                table.put_item(Item=record, ConditionExpression="attribute_not_exists(pk)")
                            elif existing != record:
                                raise ValueError(f"Destination mismatch in {kind}")
                            if track:
                                checkpoint.execute("INSERT INTO completed VALUES (?,?)",(key_digest,digest))
                    count += 1
                    if checkpoint is not None and count % 100 == 0:
                        checkpoint.commit()
            if checkpoint is not None:
                checkpoint.commit()
            print(kind, count)
        manifest.check_links()
        if args.mode == "verify":
            manifest.reconcile(table)


if __name__ == "__main__":
    main()
