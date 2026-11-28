import unittest
from datetime import datetime, timezone
from uuid import uuid4
from import_data import records


class MappingTests(unittest.TestCase):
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
        result, = records("scheduledposts", row, {}, None)
        self.assertEqual((result["pk"], result["status"], result["mediaId"]), ("POST#13","published","existing"))

    def test_identity_and_preferences_survive_import(self):
        ident = uuid4()
        row = dict(Id=ident, Email=" User@example.com ", DisplayName="Member", PasswordHash="original", IsAdmin=False)
        profile, reservation = records("users", row, {ident:[3,1]}, None)
        self.assertEqual(profile["categoryIds"], [1,3])
        self.assertEqual(profile["passwordHash"], "original")
        self.assertEqual(reservation["userId"], str(ident))
        self.assertEqual(reservation["pk"], "EMAIL#user@example.com")
