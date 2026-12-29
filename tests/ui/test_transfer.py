"""Подтверждение переноса и копирования в автономном окне без учётных записей."""
import unittest

from playwright.sync_api import expect

if __package__:
    from . import test_day as day
else:
    import test_day as day


WORK = dict(day.CALENDAR, canCreate=True)
HOME = dict(day.HOME, canCreate=True)
ITEM = dict(day.MEETING, joinUrl=None, canRespond=False, canEdit=True, canMove=True, canCopy=True)


class TransferTests(unittest.TestCase):
    setUpClass = classmethod(day.DayTests.setUpClass.__func__)
    setUp = day.DayTests.setUp
    tearDown = day.DayTests.tearDown
    receive = day.DayTests.receive
    state = day.DayTests.state
    sent = day.DayTests.sent
    preview = day.DayTests.transfer_preview

    def snapshot(self, *items, target=HOME):
        self.receive("state", dict(calendars=[WORK, target], events=items))

    def choose(self):
        self.el("#events .ev").first.click(button="right")
        self.el('.menu-sub[data-part="move"]').hover()
        self.el("[data-move]").click()
        return self.sent("previewTransfer")[-1]

    def edit(self, item=ITEM):
        self.snapshot(item)
        self.el("#events .ev").click()
        self.el("#edit-open").click()
        self.el("#edit-subject").fill("Другое название")
        self.el("#edit-body").fill("Текст только для записи")
        self.el("#edit-calendar .picker-value").click()
        self.el('#edit-calendar [data-id="icloud:home"]').click()
        self.el("#edit-save").click()

    def assert_no_writes(self):
        for kind in ["moveEvent", "copyEvent", "updateEvent", "deleteEvent", "createEvent"]:
            self.assertEqual([], self.sent(kind))

    def test_cancel_read_and_ignore_late_preview(self):
        self.snapshot(ITEM)
        first = self.choose()
        expect(self.el("#transfer-cancel")).to_be_focused()
        self.page.keyboard.press("Escape")
        self.assertEqual([dict(requestId=first["requestId"])], self.sent("cancelTransfer"))
        second = self.choose()
        self.assertNotEqual(first["requestId"], second["requestId"])
        self.preview(requestId=first["requestId"], subject="Старая встреча")
        expect(self.el("#transfer-dialog")).not_to_contain_text("Старая встреча")
        expect(self.el("#transfer-move")).to_have_count(0)
        self.preview()
        expect(self.el("#transfer-copy")).to_be_enabled()
        self.page.keyboard.press("Enter")
        expect(self.el("#transfer-dialog")).to_be_hidden()
        self.assertEqual(2, len(self.sent("cancelTransfer")))
        self.assert_no_writes()

    def test_series_disclosure_and_copy_without_deleting_source(self):
        self.page.set_viewport_size(dict(width=983, height=510))
        self.receive("theme", dict(dark=True))
        item = dict(ITEM, calendarId=HOME["id"], canDelete=False, canMove=False, recurring=True)
        self.snapshot(item)
        request = self.choose()
        self.assertEqual(WORK["id"], request["calendarId"])
        self.preview(requiresDisclosure=True, private=True, free=True, hasBody=True, hasLocation=True,
                     dates=["2026-12-28T10:00:00", "2027-01-04T10:00:00"],
                     excluded=["2027-01-11T10:00:00"], changed=["2027-01-18T11:00:00"],
                     recurrenceText="По понедельникам до 1 марта", sourceReminders=[0, 15], targetReminders=[0],
                     sourceZone="Etc/GMT-4", targetZone="UTC", warnings=["Проверь время"],
                     canMove=False, moveReason="Нельзя удалить исходник.")
        dialog = self.el("#transfer-dialog")
        for text in ["По понедельникам", "28 декабря", "11 января", "18 января", "11:00",
                     "Нельзя удалить исходник", "Свободно", "Приватная встреча", "Проверь время",
                     "Etc/GMT-4", "UTC", "За 15 мин", "Описание есть", "Место указано"]:
            expect(dialog).to_contain_text(text)
        expect(self.el("#transfer-cancel")).to_be_in_viewport()
        expect(self.el("#transfer-copy")).to_be_in_viewport()
        expect(self.el("#transfer-series")).to_be_in_viewport()
        expect(self.el("#transfer-disclosure")).to_be_in_viewport()
        self.el("#transfer-series").check()
        expect(self.el("#transfer-copy")).to_be_disabled()
        self.el("#transfer-disclosure").check()
        expect(self.el("#transfer-move")).to_be_disabled()
        self.assert_no_writes()
        self.el("#transfer-copy").click()
        command, = self.sent("copyEvent")
        self.assertTrue(command["wholeSeries"] and command["disclosureConfirmed"])
        self.assertEqual("preview", command["previewToken"])
        self.assertEqual(item["revision"], command["revision"])
        self.assertFalse(self.sent("moveEvent"))
        self.assertFalse(self.sent("cancelTransfer"))
        self.receive("copyResult", dict(ok=True, operationId=command["operationId"], awaitingSync=True))
        expect(self.el("#transfer-dialog")).to_contain_text("Копия создана")
        self.el("#transfer-cancel").click()
        self.assertFalse(self.page.evaluate("waitingForRead.has('a')"))
        self.el("#events .ev").click()
        expect(self.el("#edit-open")).to_be_visible()
        self.assertFalse(self.sent("deleteEvent"))

    def test_edit_cancel_preserves_text_and_copy_sends_exact_preview_fields_once(self):
        self.edit()
        self.preview(hasBody=True)
        expect(self.el("#transfer-dialog")).not_to_contain_text("Текст только для записи")
        self.page.keyboard.press("Escape")
        expect(self.el("#edit-subject")).to_have_value("Другое название")
        expect(self.el("#edit-body")).to_have_value("Текст только для записи")
        self.assert_no_writes()
        self.el("#edit-save").click()
        self.preview(hasBody=True, token="second")
        self.preview(hasBody=True, token="stale")
        self.el("#transfer-copy").evaluate("el => { el.click(); el.click() }")
        copy, = self.sent("copyEvent")
        preview = self.sent("previewTransfer")[-1]
        self.assertEqual({k: v for k, v in preview.items() if k != "requestId"},
                         {k: v for k, v in copy.items() if k not in ["operationId", "disclosureConfirmed", "previewToken"]})
        self.assertFalse(copy["disclosureConfirmed"])
        self.assertEqual("second", copy["previewToken"])
        self.assertNotIn("startLocal", copy)
        self.assertNotIn("notify", copy)
        self.assertFalse(self.sent("updateEvent"))
        self.receive("moveResult", dict(operationId=copy["operationId"], ok=True))
        expect(self.el("#edit-save")).to_be_disabled()
        self.receive("copyResult", dict(operationId=copy["operationId"], ok=False, message="Версия изменилась"))
        expect(self.el("#edit-error")).to_contain_text("Версия изменилась")
        expect(self.el("#edit-body")).to_be_editable()
        self.el("#edit-save").click()
        self.assertEqual(3, len(self.sent("previewTransfer")))
        self.assertEqual([copy], self.sent("copyEvent"))

    def test_revision_and_target_rights_invalidate_preview(self):
        for args in [dict(items=[dict(ITEM, revision="changed")]),
                     dict(items=[ITEM], target=day.HOME), dict(items=[])]:
            self.snapshot(ITEM)
            self.choose()
            self.preview()
            self.snapshot(*args["items"], target=args.get("target", HOME))
            expect(self.el("#transfer-dialog")).to_contain_text("изменились")
            expect(self.el("#transfer-move, #transfer-copy")).to_have_count(0)
            self.preview()
            self.el("#transfer-cancel").click()
        self.assertEqual(3, len(self.sent("cancelTransfer")))
        self.assert_no_writes()

    def test_expired_missing_and_malformed_confirmation_cannot_write(self):
        self.snapshot(ITEM)
        for bad in [dict(token=""), dict(dates=["invalid"]), dict(recurring=True),
                    dict(expiresUtc="2026-12-21T06:02:00Z")]:
            self.choose()
            self.preview(**bad)
            expect(self.el("#transfer-move, #transfer-copy")).to_have_count(0)
            self.el("#transfer-cancel").click()
        self.choose()
        self.preview(expiresUtc="2026-12-21T06:02:01Z")
        expect(self.el("#transfer-move")).to_be_enabled()
        self.page.clock.fast_forward(1100)
        expect(self.el("#transfer-dialog")).to_contain_text("истёк")
        expect(self.el("#transfer-move, #transfer-copy")).to_have_count(0)
        self.assert_no_writes()

    def test_privacy_discards_approval_but_preserves_original_edit(self):
        self.edit()
        self.preview(subject="Другое название", warnings=["Контрольный маркер"])
        self.receive("privacy", dict(mode="maximum"))
        self.preview(warnings=["Контрольный маркер"])
        expect(self.el("#transfer-dialog")).to_be_hidden()
        self.assertNotIn("Контрольный маркер", self.page.content())
        self.receive("privacy", dict(mode="normal"))
        self.snapshot(ITEM)
        expect(self.el("#edit-body")).to_have_value("Текст только для записи")
        self.el("#edit-save").click()
        self.assertEqual(2, len(self.sent("previewTransfer")))
        self.receive("resetSession", {})
        self.preview(warnings=["Контрольный маркер"])
        expect(self.el("#transfer-dialog")).to_be_hidden()
        self.assertNotIn("Контрольный маркер", self.page.content())
        self.assert_no_writes()

    def test_only_eligible_source_and_destination(self):
        for item, target in [(dict(ITEM, attendees=[dict(name="Другой")]), HOME),
                             (dict(ITEM, revision=""), HOME), (ITEM, day.HOME)]:
            self.snapshot(item, target=target)
            self.el("#events .ev").click(button="right")
            expect(self.el('.menu-sub[data-part="move"]')).to_be_hidden()
            self.page.mouse.click(10, 10)
        self.snapshot(dict(ITEM, canEdit=False, canDelete=False, canMove=False))
        self.choose()
        self.preview()
        expect(self.el("#transfer-copy")).to_be_enabled()
        expect(self.el("#transfer-move")).to_be_disabled()
        self.assert_no_writes()

    def test_partial_move_offers_verified_records_including_hidden_calendar(self):
        self.receive("settings", dict(hidden=[HOME["id"]]))
        self.snapshot(ITEM)
        self.choose()
        self.preview()
        self.el("#transfer-move").click()
        command, = self.sent("moveEvent")
        target = dict(ITEM, calendarId=HOME["id"], id="new", subject="Найденная запись")
        self.snapshot(ITEM, target)
        self.receive("moveResult", dict(operationId=command["operationId"], ok=False, partial=True,
                                        sourceId="a", targetId="new", message="Исходник не удалён"))
        expect(self.el("#transfer-dialog")).to_contain_text("Исходник не удалён")
        expect(self.el("#transfer-move, #transfer-copy")).to_have_count(0)
        expect(self.el("[data-open=source]")).to_be_visible()
        self.el("[data-open=target]").click()
        expect(self.el(".insp-title")).to_have_text("Найденная запись")
        self.assertEqual([command], self.sent("moveEvent"))
        self.assertFalse(self.sent("copyEvent"))
        self.assertFalse(self.sent("deleteEvent"))
        self.assertFalse(self.sent("saveSettings"))

    def test_unknown_outcome_never_guesses_from_identical_title(self):
        self.snapshot(ITEM)
        self.choose()
        self.preview()
        self.el("#transfer-copy").click()
        command, = self.sent("copyEvent")
        self.snapshot(ITEM, dict(ITEM, calendarId=HOME["id"], id="similar"))
        self.receive("copyResult", dict(operationId=command["operationId"], ok=False, partial=True,
                                        message="Ответ не получен"))
        expect(self.el("#transfer-dialog")).to_contain_text("Не повторяй")
        expect(self.el("#transfer-dialog [data-open]")).to_have_count(0)
        self.page.keyboard.press("Enter")
        self.assertEqual([command], self.sent("copyEvent"))
        self.assertFalse(self.page.evaluate("waitingForRead.has('a')"))

    def test_partial_move_blocks_only_unverified_old_revision_until_new_read(self):
        self.snapshot(ITEM)
        self.choose()
        self.preview()
        self.el("#transfer-move").click()
        move, = self.sent("moveEvent")
        status = dict(group="Exchange", fullSuccessStartedUtc="2026-12-21T06:02:01Z")
        self.receive("syncStatus", dict(sources=[dict(status, failed=True)]))
        self.receive("moveResult", dict(operationId=move["operationId"], ok=False, partial=True,
                                        pendingSinceUtc="2026-12-21T06:02:00Z"))
        self.el("#transfer-cancel").click()
        self.el("#events .ev").click(button="right")
        expect(self.el("#event-menu")).to_be_hidden()
        expect(self.el("#toast")).to_contain_text("Результат переноса не подтверждён")
        self.receive("syncStatus", dict(sources=[status]))
        self.el("#events .ev").click(button="right")
        expect(self.el("#event-menu")).to_be_visible()
        self.assertEqual([move], self.sent("moveEvent"))

    def test_partial_move_does_not_wait_after_successful_read_removed_source(self):
        self.snapshot(ITEM)
        self.choose()
        self.preview()
        self.el("#transfer-move").click()
        move, = self.sent("moveEvent")
        self.snapshot()
        self.receive("syncStatus", dict(sources=[dict(group="Exchange", fullSuccessStartedUtc="2026-12-21T06:02:01Z")]))
        self.receive("moveResult", dict(operationId=move["operationId"], ok=False, partial=True,
                                        pendingSinceUtc="2026-12-21T06:02:00Z"))
        self.assertFalse(self.page.evaluate("awaitingSync || waitingForRead.size > 0"))
        expect(self.el("#transfer-dialog [data-open]")).to_have_count(0)

    def test_error_from_host_is_plain_text_and_keeps_draft(self):
        self.edit()
        self.receive("transferPreview", dict(requestId=self.sent("previewTransfer")[0]["requestId"],
                                             ok=False, message="<img src=x> Файл не поддерживается"))
        expect(self.el("#transfer-dialog img")).to_have_count(0)
        expect(self.el("#transfer-dialog")).to_contain_text("<img src=x>")
        self.el("#transfer-cancel").click()
        expect(self.el("#edit-subject")).to_have_value("Другое название")
        self.assert_no_writes()


if __name__ == "__main__":
    unittest.main()
