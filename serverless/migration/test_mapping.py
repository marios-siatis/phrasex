import unittest
from datetime import datetime, timezone
from uuid import uuid4
from import_data import Manifest, records
from unittest.mock import Mock


class MappingTests(unittest.TestCase):
    def test_manifest_detects_collisions_and_orphans(self):
        manifest = Manifest()
        manifest.add("USER#1", "PROFILE")
        with self.assertRaisesRegex(ValueError, "same destination key"):
            manifest.add("USER#1", "PROFILE")
        manifest.reference("QUOTE#2", "META")
        with self.assertRaisesRegex(ValueError, "referenced records"):
            manifest.check_links()
        manifest.add("QUOTE#2", "META")
        manifest.check_links()

    def test_verification_checks_later_pages_for_unexpected_rows(self):
        manifest = Manifest()
        manifest.add("USER#1", "PROFILE")
        expected = dict(pk="USER#1", sk="PROFILE")
        table = Mock()
        table.scan.side_effect = [dict(Items=[expected], LastEvaluatedKey=expected),
                                  dict(Items=[dict(pk="POST#2", sk="META")])]
        with self.assertRaisesRegex(ValueError, "Unexpected destination"):
            manifest.reconcile(table)
        self.assertEqual(table.scan.call_args.kwargs["ExclusiveStartKey"], expected)
    def test_catalog_indexes_public_fields_and_keeps_source_metadata_private(self):
        row = dict(id=uuid4(), quote="Love", author="Zoë", category="Art", createdbyid=uuid4(),
                   createdat=datetime.now(timezone.utc), logoname="brand.png", sourceimageurl="source",
                   finalimageurl="rendered", attribution=None)
        quote, *index = records("quoteimages", row, {}, None)
        self.assertEqual(quote["finalImageUrl"], "rendered")
        partitions = {r["pk"] for r in index}
        self.assertTrue({"CATALOG#ALL", "CATALOG#GRAM#ove", "CATALOG#GRAM#zoë",
                         "CATALOG#GRAM#rt", "CATALOG#GRAM#a"}.issubset(partitions))
        self.assertEqual(len(partitions), len(index))
        self.assertTrue(all(set(r) == {"pk", "sk", "quoteId"} for r in index))
    def test_published_history_does_not_enqueue(self):
        now = datetime.now(timezone.utc)
        row = dict(id=13, posted=True, instagrammediaid="existing", scheduledat=now,
                   createdat=now, instagramaccountid=12, quoteimageid=uuid4())
        *references, result = records("scheduledposts", row, {}, None)
        self.assertEqual(len(references), 2)
        self.assertEqual((result["pk"], result["status"], result["mediaId"]), ("POST#13","published","existing"))

    def test_identity_and_preferences_survive_import(self):
        ident = uuid4()
        row = dict(Id=ident, Email=" User@example.com ", DisplayName="Member", PasswordHash="original", IsAdmin=False)
        profile, reservation = records("users", row, {ident:[3,1]}, None)
        self.assertEqual(profile["categoryIds"], [1,3])
        self.assertEqual(profile["passwordHash"], "original")
        self.assertEqual(reservation["userId"], str(ident))
        self.assertEqual(reservation["pk"], "EMAIL#user@example.com")
