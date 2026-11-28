import json
import unittest
from unittest.mock import Mock
from worker import dispatch

ENV = dict(GROUP="staging", PUBLISHER_ARN="publisher", TARGET_ROLE="role", TABLE="table", DLQ_ARN="dead")


class DispatcherTests(unittest.TestCase):
    def setUp(self):
        self.scheduler = Mock()
        self.scheduler.exceptions.ConflictException = type("Conflict", (Exception,), {})
        self.scheduler.exceptions.ResourceNotFoundException = type("Missing", (Exception,), {})
        self.table = Mock()
        self.row = {"pk":{"S":"OUTBOX#SCHEDULE"},"sk":{"S":"key"},"postId":{"N":"42"},
                    "version":{"N":"2"},"scheduledAtEpoch":{"N":"1234"},"action":{"S":"upsert"}}

    def run_dispatch(self):
        dispatch(self.row, self.scheduler, self.table, ENV, 200)

    def test_overdue_reschedule_targets_current_version(self):
        self.run_dispatch()
        self.scheduler.delete_schedule.assert_called_once_with(GroupName="staging", Name="post-42-v1")
        args = self.scheduler.create_schedule.call_args.kwargs
        self.assertEqual(args["ScheduleExpression"], "at(1970-01-01T00:04:20)")
        self.assertEqual(json.loads(args["Target"]["Input"]), {"postId":42,"version":2})
        self.table.delete_item.assert_called_once()

    def test_transient_failure_preserves_durable_intent(self):
        self.scheduler.create_schedule.side_effect = RuntimeError("unavailable")
        with self.assertRaises(RuntimeError):
            self.run_dispatch()
        self.table.delete_item.assert_not_called()

    def test_replayed_create_acknowledges_matching_target(self):
        self.scheduler.create_schedule.side_effect = self.scheduler.exceptions.ConflictException()
        self.scheduler.get_schedule.return_value = {"Target":{"Arn":"publisher","Input":'{"postId":42,"version":2}'}}
        self.run_dispatch()
        self.table.delete_item.assert_called_once()

    def test_cancel_already_removed_schedule(self):
        self.row["action"]["S"] = "cancel"
        self.scheduler.delete_schedule.side_effect = self.scheduler.exceptions.ResourceNotFoundException()
        self.run_dispatch()
        self.scheduler.create_schedule.assert_not_called()
        self.table.delete_item.assert_called_once()
