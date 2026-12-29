"""Автономные входящие Exchange. Веб-мост и буфер обмена заменены заглушками."""
import unittest

from playwright.sync_api import expect

if __package__:
    from . import test_day as day
else:
    import test_day as day


ITEM = dict(day.MEETING, joinUrl=None, organizer="Ольга", organizerEmail="olga@example.org")
SERIES = dict(ITEM, seriesId="series-1", recurring=True)
CONFLICT = dict(conflictCount=2, conflictMinutes=40, fullConflict=False,
                workConflicts=1, personalConflicts=1, incomplete=False)
SLOTS = [dict(startLocal=f"2026-12-21T{h}:00:00", endLocal=f"2026-12-21T{h+1}:00:00",
              zone="UTC+04:00") for h in range(11, 14)]


class InvitationTests(unittest.TestCase):
    setUpClass = classmethod(day.DayTests.setUpClass.__func__)
    setUp = day.DayTests.setUp
    tearDown = day.DayTests.tearDown
    state = day.DayTests.state
    sent = day.DayTests.sent
    receive = day.DayTests.receive
    preview = day.DayTests.invitation_details

    def snapshot(self, *rows):
        self.receive("state", dict(calendars=[dict(day.CALENDAR, pending=1)], inbox=rows, events=rows))

    def status(self, action="accepted", series=False):
        self.el("#events .ev").first.click()
        self.el("#my-status").click()
        attr = "data-response-series" if series else "data-response"
        self.el(f"#status-menu [{attr}={action}]").click()
        return self.sent("requestInvitation")[-1]

    def no_action(self):
        for action in ["respond", "createEvent", "updateEvent", "saveSettings"]:
            self.assertEqual([], self.sent(action))

    def test_group_by_calendar_and_series_only_and_summarize_conflicts(self):
        second = dict(SERIES, id="b", startLocal="2026-12-28T10:00", endLocal="2026-12-28T11:00",
                      **CONFLICT, conflicts=[dict(calendarId=day.HOME["id"], subject="Скрытая тема")])
        other = dict(day.CALENDAR, id="exchange:other", name="Ещё один", pending=1)
        rows = [second, SERIES, dict(SERIES, id="c", calendarId=other["id"]),
                dict(ITEM, id="d", recurring=True), dict(ITEM, id="e", recurring=True)]
        self.receive("settings", dict(hidden=[day.HOME["id"]]))
        self.receive("state", dict(calendars=[dict(day.CALENDAR, pending=3), other], events=[SERIES], inbox=rows))
        self.el("#open-inbox").click()
        expect(self.el("#inbox-count")).to_have_text("4")
        expect(self.el(".invite-group")).to_have_count(1)
        group = self.el(".invite-group summary")
        for text in ["Без ответа · 2", "21 декабря", "Дат с пересечением · 1", "Рабочие · 1", "Личные · 1"]:
            expect(group).to_contain_text(text)
        expect(self.el(".invitation:visible")).to_have_count(3)
        group.press("Enter")
        expect(self.el(".invitation:visible")).to_have_count(5)
        detail = self.el('.invitation[data-id="b"]')
        expect(detail).to_contain_text("Часть времени занята · 40 мин")
        expect(detail).to_contain_text("скрытом календаре")
        expect(self.el("#day-overview")).not_to_contain_text("Скрытая тема")
        self.no_action()

    def test_incomplete_and_hidden_are_not_listed_as_free(self):
        hidden = dict(ITEM, id="b", subject="Закрытая тема", calendarId=day.HOME["id"], incomplete=True)
        past = dict(ITEM, id="c", startLocal="2026-12-20T08:00", endLocal="2026-12-20T09:00")
        full = dict(ITEM, id="d", conflictMinutes=60, conflictCount=2, fullConflict=True)
        self.receive("settings", dict(hidden=[day.HOME["id"]]))
        self.snapshot(hidden, past, full, ITEM)
        self.el("#open-inbox").click()
        panel = self.el("#day-overview")
        for text in ["Требуют внимания · 2", "Без пересечений · 1", "Прошедшие · 1",
                     "Не все календари проверены", "Всё время занято · 60 мин"]:
            expect(panel).to_contain_text(text)
        expect(panel).not_to_contain_text("Закрытая тема")
        expect(self.el('.invitation[data-id="c"]')).to_be_hidden()
        self.no_action()

    def test_decision_is_cancelled_by_escape_backdrop_and_default_button_without_timeout(self):
        self.snapshot(ITEM)
        for action in ["escape", "outside", "enter"]:
            request = self.status()
            self.preview(ITEM)
            self.page.clock.fast_forward(8000)
            expect(self.el("#notify-cancel")).to_be_focused()
            self.no_action()
            if action == "outside":
                self.page.mouse.click(8, 8)
            else:
                self.page.keyboard.press("Escape" if action == "escape" else "Enter")
            expect(self.el("#notify-overlay")).to_be_hidden()
            self.assertEqual(dict(requestId=request["requestId"]), self.sent("cancelInvitation")[-1])
            self.no_action()

    def test_series_impact_and_recipient_visible_before_explicit_email(self):
        self.page.set_viewport_size(dict(width=983, height=510))
        self.receive("settings", dict(secondMonitor=True))
        self.receive("theme", dict(dark=True))
        self.snapshot(SERIES)
        request = self.status("tentative", series=True)
        self.assertTrue(request["wholeSeries"])
        self.assertEqual("tentative", request["response"])
        dates = [dict(SERIES, **CONFLICT), dict(SLOTS[0], conflictCount=0, incomplete=False)]
        self.preview(SERIES, count=2, conflictedDates=1, dates=dates, **CONFLICT)
        dialog = self.el("#notify-overlay")
        for text in ["Возможно", "Ответ на весь ряд", "вне загруженного периода", "1 из 2",
                     "Рабочие · 1", "Личные · 1", "host@example.org"]:
            expect(dialog).to_contain_text(text)
        self.el(".invitation-dates summary").click()
        expect(dialog).to_contain_text("40 мин")
        expect(self.el("#notify-yes")).to_be_in_viewport()
        backgrounds = self.page.evaluate("""() => ['notify-cancel', 'notify-no', 'notify-yes']
            .map(id => getComputedStyle(document.getElementById(id)).backgroundColor)""")
        self.assertEqual(backgrounds[0], backgrounds[2])
        self.assertNotEqual(backgrounds[0], backgrounds[1])
        self.no_action()
        self.el("#notify-yes").evaluate("el => { el.click(); el.click() }")
        command, = self.sent("respond")
        self.assertEqual(dict(id="a", revision="first", response="tentative", wholeSeries=True,
                              notify=True, previewToken="confirmed", operationId=command["operationId"]), command)
        self.assertFalse(self.sent("cancelInvitation"))

    def test_context_single_without_address_can_only_record_without_email(self):
        self.snapshot(SERIES)
        self.el("#events .ev").click(button="right")
        self.el('[data-respond="declined"]').click()
        request, = self.sent("requestInvitation")
        self.assertFalse(request["wholeSeries"])
        self.preview(SERIES, canNotify=False, organizerEmail=None, incomplete=True)
        expect(self.el("#notify-overlay")).to_contain_text("Только эта дата")
        expect(self.el("#notify-overlay")).to_contain_text("Не все календари проверены")
        expect(self.el("#notify-yes")).to_be_disabled()
        self.no_action()
        self.el("#notify-no").click()
        command, = self.sent("respond")
        self.assertEqual(("declined", False, False), (command["response"], command["wholeSeries"], command["notify"]))

    def test_context_series_uses_separate_scope_and_cancellation(self):
        self.snapshot(SERIES)
        self.el("#events .ev").click(button="right")
        self.el('.menu-sub[data-part="series"]').hover()
        self.el('[data-respond-series="accepted"]').click()
        request, = self.sent("requestInvitation")
        self.assertTrue(request["wholeSeries"])
        self.preview(SERIES)
        self.el("#notify-cancel").click()
        self.no_action()

    def test_rejects_stale_response_and_discards_on_version_or_conflict_change(self):
        self.snapshot(ITEM)
        first = self.status()
        self.page.keyboard.press("Escape")
        self.status()
        self.preview(ITEM, requestId=first["requestId"])
        expect(self.el("#notify-yes")).to_have_count(0)
        self.preview(ITEM)
        self.snapshot(dict(ITEM, **CONFLICT))
        expect(self.el("#notify-overlay")).to_contain_text("изменились")
        expect(self.el("#notify-no")).to_have_count(0)
        self.page.keyboard.press("Escape")
        self.status()
        self.preview(ITEM)
        self.snapshot(dict(ITEM, revision="changed"))
        expect(self.el("#notify-no")).to_have_count(0)
        self.no_action()

    def test_malformed_decisions_and_expired_tokens_require_another_preview(self):
        self.snapshot(ITEM)
        for wrong in [dict(response="declined"), dict(wholeSeries=True), dict(id="other"),
                      dict(previewToken=None), dict(expiresUtc="2026-12-21T06:02:01Z")]:
            self.status()
            self.preview(ITEM, **wrong)
            self.page.clock.fast_forward(1500)
            expect(self.el("#notify-no, #notify-yes")).to_have_count(0)
            self.page.keyboard.press("Escape")
        self.no_action()

    def test_private_mode_erases_contact_and_late_message_even_after_session_reset(self):
        self.snapshot(ITEM)
        self.status()
        self.preview(ITEM, organizerEmail="marker@example.org", alternatives=SLOTS)
        self.receive("privacy", dict(mode="personal"))
        self.preview(ITEM, organizerEmail="marker@example.org")
        self.assertNotIn("marker@example.org", self.page.content())
        expect(self.el("#notify-overlay, #open-inbox, #open-changes").filter(visible=True)).to_have_count(0)
        self.receive("resetSession", None)
        self.receive("privacy", dict(mode="normal"))
        self.snapshot(ITEM)
        self.preview(ITEM, organizerEmail="marker@example.org")
        self.assertNotIn("marker@example.org", self.page.content())
        self.no_action()

    def test_alternatives_copy_only_times_tz_and_expire_without_sending(self):
        self.page.evaluate("""Object.defineProperty(navigator,'clipboard',{value:{
            writeText: async text => { window.copied = text; }}})""")
        self.snapshot(ITEM)
        self.el("#events .ev").click()
        self.el('[data-plan="alternatives"]').click()
        request, = self.sent("requestInvitation")
        self.assertFalse(request.get("response"))
        self.preview(ITEM, alternatives=SLOTS, alternativeReason=None, freshUntilUtc="2026-12-21T06:02:05Z")
        expect(self.el("#invitation-options")).to_contain_text("09:00 до 18:00")
        expect(self.el("#invitation-options li")).to_have_count(3)
        expect(self.el("#notify-no, #notify-yes")).to_have_count(0)
        self.assertFalse(self.page.evaluate("window.copied"))
        self.el("#invitation-copy").click()
        copied = self.page.evaluate("window.copied")
        self.assertIn("11:00–12:00", copied)
        self.assertIn("UTC+04:00", copied)
        self.assertNotIn(ITEM["subject"], copied)
        self.assertNotIn("example.org", copied)
        self.page.clock.fast_forward(6000)
        expect(self.el("#invitation-copy")).to_have_count(0)
        self.el("#invitation-refresh").click()
        self.assertEqual([None], self.sent("refresh"))
        self.receive("refreshDone", dict(ok=True))
        self.assertEqual(2, len(self.sent("requestInvitation")))
        self.preview(ITEM, alternatives=SLOTS, alternativeReason=None)
        expect(self.el("#invitation-copy")).to_be_visible()
        self.no_action()

    def test_new_hidden_event_removes_outdated_alternative_before_copy(self):
        self.receive("settings", dict(hidden=[day.HOME["id"]]))
        self.snapshot(ITEM)
        self.el("#events .ev").click()
        self.el('[data-plan="alternatives"]').click()
        self.preview(ITEM, alternatives=SLOTS, alternativeReason=None)
        expect(self.el("#invitation-options li")).to_have_count(3)
        hidden = dict(ITEM, id="home", calendarId=day.HOME["id"], canRespond=False,
                      startLocal="2026-12-21T11:30:00", endLocal="2026-12-21T13:15:00")
        self.receive("state", dict(events=[ITEM, hidden], calendars=[day.CALENDAR, day.HOME], inbox=[ITEM]))
        expect(self.el("#invitation-copy")).to_have_count(0)
        expect(self.el("#invitation-refresh")).to_be_visible()
        self.no_action()

    def test_explicit_refresh_recovers_from_incomplete_and_requires_new_confirmation(self):
        self.snapshot(dict(ITEM, incomplete=True))
        request = self.status()
        self.preview(ITEM, incomplete=True, freshUntilUtc=None)
        self.el("#invitation-refresh").click()
        self.assertEqual([dict(requestId=request["requestId"])], self.sent("cancelInvitation"))
        self.snapshot(dict(ITEM, incomplete=False))
        self.receive("refreshDone", dict(ok=True))
        self.assertEqual(2, len(self.sent("requestInvitation")))
        expect(self.el("#notify-no")).to_have_count(0)
        self.preview(ITEM, previewToken="new-token", alternatives=SLOTS, alternativeReason=None)
        self.no_action()
        expect(self.el("#invitation-copy")).to_be_visible()
        self.el("#notify-no").click()
        self.assertEqual("new-token", self.sent("respond")[0]["previewToken"])

    def test_removed_distant_occurrence_returns_to_inbox(self):
        distant = dict(ITEM, startLocal="2027-01-21T11:00:00", endLocal="2027-01-21T12:00:00")
        self.receive("state", dict(calendars=[day.CALENDAR], events=[], shownDate="2026-12-21", inbox=[distant]))
        self.el("#open-inbox").click()
        self.el(".invitation").click()
        self.receive("state", dict(calendars=[day.CALENDAR], events=[], shownDate="2027-01-21", inbox=[]))
        expect(self.el("#day-overview")).to_contain_text("Нет приглашений")
        expect(self.el("#open-inbox")).to_have_attribute("aria-pressed", "true")
        self.no_action()


if __name__ == "__main__":
    unittest.main()
