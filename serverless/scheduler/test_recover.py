import unittest
from unittest.mock import Mock, patch
from recover import reconcile


class RecoveryTests(unittest.TestCase):
    def test_live_lease_cannot_be_recovered(self):
        table = Mock()
        table.get_item.return_value = {"Item":{"status":"claimed","leaseUntilEpoch":10**15}}
        self.assertEqual(reconcile(table,None,1,True),"active lease")
        table.update_item.assert_not_called()

    @patch.dict("os.environ", {"KEY_ARN":"test"})
    @patch("recover.graph_get", return_value={"status_code":"PUBLISHED"})
    def test_published_container_reconciles_without_posting(self, lookup):
        table, kms = Mock(), Mock()
        table.get_item.side_effect = [
            {"Item":{"status":"needs_reconciliation","claimId":"old","version":2,"containerId":"123","instagramAccountId":9}},
            {"Item":{"accessToken":b"ciphertext"}}]
        kms.decrypt.return_value = {"Plaintext":b"fixture"}
        self.assertEqual(reconcile(table,kms,1,True),"published")
        lookup.assert_called_once_with("123?fields=status_code","fixture")
        values = table.update_item.call_args.kwargs["ExpressionAttributeValues"]
        self.assertEqual((values[":claim"],values[":version"],values[":evidence"]),("old",2,"PUBLISHED"))
