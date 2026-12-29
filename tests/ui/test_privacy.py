"""Приватность и смена снимков в автономном окне с искусственными встречами."""
import unittest

from playwright.sync_api import expect

if __package__:
    from . import test_day as day
else:
    import test_day as day


HIDDEN = dict(day.MEETING, subject="Контрольный маркер", canEdit=True, canSetReminders=True,
              organizer="маркер", location="маркер", body="См. https://example.com/marker",
              links=[dict(url="https://example.com/marker", service="Zoom"),
                     dict(url="https://example.com/marker.pdf")])
SOURCES = [dict(day.CALENDAR, name="маркер"), dict(day.HOME, name="маркер")]


class PrivacyTests(unittest.TestCase):
    # Заимствуем только стенд, без повторного запуска сценариев DayTests.
    setUpClass = classmethod(day.DayTests.setUpClass.__func__)
    setUp = day.DayTests.setUp
    tearDown = day.DayTests.tearDown
    receive = day.DayTests.receive
    state = day.DayTests.state
    sent = day.DayTests.sent
    new_event = day.DayTests.new_event

    def mode(self, name, **details):
        self.receive("privacy", dict(mode=name, **details))

    def check_clean(self):
        # Видимый текст, закрытые карточки, href, подсказки и сами поля ввода.
        document = self.page.content() + self.page.evaluate(
            """() => Array.from(document.querySelectorAll('input,textarea'), el => el.value).join()""")
        for marker in ["маркер", "marker"]:
            self.assertNotIn(marker, document.lower())

    def test_menu_duration_channel_and_timer_are_separate(self):
        self.page.set_viewport_size(dict(width=983, height=510))
        self.mode("normal", lastMode="maximum", privacyHotkey=False)
        self.el("#privacy-open").click()
        expect(self.el("#privacy-shortcut")).to_contain_text("недоступно")
        self.el("#privacy-pipe").check()
        self.assertEqual([dict(protectPipe=True)], self.sent("setPrivacy"))
        self.mode("normal", protectPipe=True)
        self.el("#privacy-duration [data-minutes='30']").click()
        self.el("#privacy-modes [data-mode=maximum]").click()
        self.assertEqual(dict(mode="maximum", minutes=30, protectPipe=True), self.sent("setPrivacy")[-1])
        self.mode("maximum", protectPipe=True, untilUtc="2026-12-21T06:32:00Z")
        expect(self.el("#privacy-open")).to_contain_text("30 мин")
        self.page.clock.fast_forward(60_000)
        expect(self.el("#privacy-open")).to_contain_text("29 мин")
        self.page.clock.fast_forward(29 * 60_000)
        self.assertEqual("maximum", self.page.evaluate("privacyUi.mode"))
        self.el("#privacy-open").click()
        self.el("#privacy-duration [data-minutes='60']").click()
        self.el("#privacy-modes [data-mode=normal]").click()
        self.assertEqual(dict(mode="normal", minutes=0, protectPipe=True), self.sent("setPrivacy")[-1])
        self.el("#privacy-open").click()
        self.page.keyboard.press("Escape")
        expect(self.el("#privacy-menu")).to_be_hidden()
        expect(self.el("#privacy-open")).to_be_focused()

    def test_immediate_clear_of_menu_inbox_inspector_and_strip(self):
        self.receive("settings", dict(secondMonitor=True))
        self.receive("state", dict(calendars=SOURCES, events=[HIDDEN], monitorEvents=[HIDDEN], inbox=[HIDDEN]))
        expect(self.el("#monitor-current")).to_contain_text("маркер")
        self.el("#open-inbox").click()
        expect(self.el(".invitation")).to_contain_text("маркер")
        self.el("#events .ev").click(button="right")
        expect(self.el("#event-menu")).to_be_visible()
        expect(self.el("#insp-body")).to_contain_text("маркер")
        self.page.evaluate("toast('маркер')")
        self.mode("maximum")
        self.check_clean()
        for control in ["#toast", "#event-menu", "#open-inbox", "#open-settings", "#new-event"]:
            expect(self.el(control)).to_be_hidden()
        self.receive("state", dict(calendars=SOURCES, events=[HIDDEN], monitorEvents=[HIDDEN], inbox=[HIDDEN]))
        self.check_clean()
        expect(self.el("#monitor-current")).to_contain_text("Занято")
        expect(self.el("#insp-body")).to_contain_text("Занято")
        expect(self.el("#cal-groups button, .plan-chip, #edit-open, .rem-pick, .plan-join")).to_have_count(0)
        self.mode("normal")
        self.check_clean()
        self.state(HIDDEN)
        expect(self.el("#insp-body")).to_contain_text("маркер")
        expect(self.el("#edit-open")).to_be_visible()

    def test_personal_keeps_only_work_links_read_only(self):
        self.mode("personal")
        url = "https://conf.example.com/meeting"
        work = dict(day.MEETING, joinUrl=url, links=[dict(url=url, service="Zoom")], canEdit=True, canSetReminders=True)
        cloud = dict(HIDDEN, id="b", calendarId=day.HOME["id"])
        private = dict(HIDDEN, id="c", masked=True, allDay=True, busy=False)
        self.receive("state", dict(calendars=[day.CALENDAR, dict(day.HOME, name="маркер")],
                                   events=[work, cloud, private]))
        self.check_clean()
        expect(self.el("#allday-items")).to_contain_text("Свободно")
        self.el('#events [data-id="a"]').click(button="right")
        self.el("#event-join").click()
        self.assertEqual([dict(id="a", revision="first", url=url)], self.sent("joinMeeting"))
        expect(self.el("#edit-open, .rem-pick, #my-status, [data-plan=remind]")).to_have_count(0)
        self.el('#events [data-id="b"]').click(button="right")
        expect(self.el("#event-menu")).to_be_hidden()
        expect(self.el("#insp-body")).to_contain_text("Занято")
        expect(self.el(".plan-join, .join-materials, #edit-open")).to_have_count(0)
        self.page.evaluate("() => { openNewEvent(30, 60); openEdit(events[0]); write('deleteEvent', {}); }")
        self.receive("accounts", dict(exchange=dict(server="marker")))
        self.receive("showUpdates", dict(exchange=dict(server="marker")))
        self.check_clean()
        self.assertFalse(self.sent("deleteEvent"))
        expect(self.el(".overlay.open, #edit-save")).to_have_count(0)

    def test_hidden_monitor_and_link_picker_drop_old_titles(self):
        self.el("[data-view=monitor]").click()
        call = dict(HIDDEN, links=[dict(url="https://marker.example.com/call", domain="marker.example.com",
                                       service="Zoom")])
        later = dict(call, id="later", startLocal="2026-12-21T11:00", endLocal="2026-12-21T11:30")
        self.receive("state", dict(calendars=SOURCES, events=[call, later], monitorEvents=[call, later]))
        for control in ["#monitor-join-current", "#monitor-join-event"]:
            self.assertIn("marker", self.el(control).get_attribute("title"))
        self.el("[data-view=day]").click()
        self.receive("chooseMeeting", dict(events=[call, later]))
        expect(self.el("dialog[open]")).to_be_visible()
        self.mode("maximum")
        self.check_clean()
        expect(self.el("dialog[open]")).to_have_count(0)
        self.receive("chooseMeeting", dict(events=[call, later]))
        self.check_clean()
        for control in ["#monitor-join-current", "#monitor-join-event"]:
            expect(self.el(control)).to_have_attribute("title", "")
            expect(self.el(control)).to_have_attribute("aria-label", "")

    def test_busy_and_maximum_colours_and_repeated_snapshot(self):
        cloud = dict(HIDDEN, id="b", calendarId=day.HOME["id"])
        for mode, colours in [("busy", 2), ("maximum", 1)]:
            self.mode(mode)
            for name in ["маркер", "маркер-2"]:
                self.receive("state", dict(calendars=SOURCES, events=[dict(HIDDEN, subject=name), cloud]))
                self.check_clean()
                self.assertEqual(colours, self.el("#events .ev").evaluate_all(
                    "els => new Set(els.map(e => e.style.getPropertyValue('--c'))).size"))
                expect(self.el(".cal-row")).to_have_count(0 if mode == "maximum" else 2)
        self.assertNotIn("Exchange", self.el("body").inner_text())
        self.assertNotIn("iCloud", self.el("body").inner_text())

    def test_protection_cancels_pending_invitation_response(self):
        self.state(HIDDEN)
        self.el("#events .ev").click(button="right")
        self.el('[data-respond="accepted"]').click()
        expect(self.el("#notify-overlay")).to_be_visible()
        self.mode("busy")
        self.check_clean()
        self.page.clock.fast_forward(6500)
        self.mode("normal")
        self.state(HIDDEN)
        expect(self.el("#notify-overlay")).to_be_hidden()
        self.assertFalse(self.sent("respond"))

    def test_preserve_edit_and_original_revision_even_across_mode_changes(self):
        self.state(HIDDEN)
        self.el("#events .ev").click()
        self.el("#edit-open").click()
        self.el("#edit-subject").fill("маркер черновика")
        self.el("#edit-attendee-new").fill("marker@example.com")
        self.el("#edit-attendee-new").press("Enter")
        self.el("#edit-body").fill("Описание")
        self.mode("personal")
        self.state(dict(HIDDEN, masked=True))
        self.check_clean()
        self.mode("maximum")
        self.check_clean()
        self.mode("normal")
        self.check_clean()
        self.state(dict(HIDDEN, revision="changed"))
        expect(self.el("#edit-subject")).to_have_value("маркер черновика")
        expect(self.el("#edit-attendees")).to_contain_text("marker@example.com")
        expect(self.el("#edit-body")).to_have_value("Описание")
        self.assertFalse(self.sent("updateEvent"))
        self.el("#edit-save").click()
        self.el("#edit-notify-no").click()
        update, = self.sent("updateEvent")
        self.assertEqual(("first", "маркер черновика"), (update["revision"], update["subject"]))

    def test_restore_creation_including_day_and_do_not_replay_after_reset(self):
        self.new_event()
        self.el("#new-subject").fill("маркер")
        self.el("#new-start").fill("23:55")
        self.el("#new-end").fill("00:20")
        self.el("#new-next-day").check()
        self.el("#new-reminder .picker-value").click()
        self.el('#new-reminder [data-minutes="0"]').click()
        self.mode("maximum")
        self.check_clean()
        self.state(day.MEETING)
        self.el("#grid-next").click()
        self.page.keyboard.press("Enter")
        self.mode("normal")
        self.state(day.MEETING)
        expect(self.el("#new-subject")).to_have_value("маркер")
        expect(self.el("#new-when")).to_contain_text("21 декабря")
        expect(self.el("#new-start")).to_have_value("23:55")
        expect(self.el("#new-end")).to_have_value("00:20")
        expect(self.el("#new-next-day")).to_be_checked()
        expect(self.el("#new-reminder")).to_have_attribute("data-value", "0")
        self.mode("busy")
        self.receive("resetSession", None)
        self.mode("normal")
        self.state(day.MEETING)
        self.check_clean()
        expect(self.el("#new-overlay")).to_be_hidden()
        self.assertFalse(self.sent("createEvent"))

    def test_password_cleared_domains_and_login_recovered_without_submission(self):
        self.receive("accounts", dict(exchange=dict(server="marker")))
        self.el("#acc-ews-user").fill("marker")
        self.el("#acc-ews-pass").fill("marker-password")
        self.el(".settings-nav [data-section=meeting]").click()
        self.el("#meeting-domains").fill("marker.example.com")
        self.el("#meeting-domains").press("Enter")
        self.mode("busy")
        self.check_clean()
        self.receive("meetingSettings", dict(domains=["marker.example.com"]))
        self.check_clean()
        self.mode("normal")
        self.receive("meetingSettings", dict(domains=[]))
        # При первой настройке снимка календарей ещё нет.
        expect(self.el("#meeting-domains")).to_have_value("marker.example.com\n")
        self.el(".settings-nav [data-section=accounts]").click()
        expect(self.el("#acc-ews-user")).to_have_value("marker")
        expect(self.el("#acc-ews-pass")).to_have_value("")
        for command in ["testAccounts", "saveAccounts", "openAccounts", "saveMeetingDomains"]:
            self.assertFalse(self.sent(command))
        self.mode("busy")
        self.receive("resetSession", None)
        self.mode("normal")
        self.receive("meetingSettings", dict(domains=[]))
        self.check_clean()

    def test_successful_pending_create_is_not_restored_or_sent_twice(self):
        self.new_event()
        self.el("#new-save").click()
        request, = self.sent("createEvent")
        self.mode("busy")
        self.receive("createResult", dict(ok=True, operationId=request["operationId"]))
        self.mode("normal")
        self.state(day.MEETING)
        expect(self.el("#new-overlay")).to_be_hidden()
        self.assertEqual([request], self.sent("createEvent"))

    def test_late_failure_restores_draft_without_private_error_or_resubmission(self):
        self.new_event()
        self.el("#new-save").click()
        request, = self.sent("createEvent")
        self.mode("busy")
        self.mode("normal")
        self.state(day.MEETING)
        expect(self.el("#new-overlay")).to_be_hidden()
        self.receive("createResult", dict(ok=False, message="маркер", operationId=request["operationId"]))
        expect(self.el("#new-subject")).to_have_value("Черновик")
        self.check_clean()
        self.assertEqual([request], self.sent("createEvent"))

    def test_near_success_releases_actions_only_after_the_write(self):
        self.el("#events .ev").click(button="right")
        self.el('[data-respond="accepted"]').click()
        day.DayTests.invitation_details(self)
        self.el("#notify-no").click()
        command, = self.sent("respond")
        self.receive("responded", dict(ok=True, operationId=command["operationId"], awaitingSync=True,
                                       pendingGroups=["Exchange"], pendingFull=False,
                                       pendingSinceUtc="2026-12-21T06:02:01Z"))
        source = dict(group="Exchange", lastSuccessStartedUtc="2026-12-21T06:02:00Z",
                      lastSuccessUtc="2026-12-21T06:02:05Z")
        self.receive("syncStatus", dict(sources=[source]))
        self.assertTrue(self.page.evaluate("awaitingSync && waitingForRead.has('a')"))
        self.receive("syncStatus", dict(sources=[dict(source, lastSuccessStartedUtc="2026-12-21T06:02:03Z")]))
        self.assertTrue(self.page.evaluate("!awaitingSync && !waitingForRead.has('a')"))

    def test_confirmed_read_before_result_without_exact_key_is_not_pending(self):
        self.state(HIDDEN)
        self.el("#events .ev").click()
        self.el("#edit-open").click()
        self.el("#edit-subject").fill("Другое название")
        self.el("#edit-save").click()
        command, = self.sent("updateEvent")
        self.state(dict(HIDDEN, id="replacement", revision="changed"))
        self.receive("updateResult", dict(ok=True, operationId=command["operationId"], awaitingSync=False))
        self.assertTrue(self.page.evaluate("!awaitingSync && !waitingForRead.size"))
        expect(self.el("#edit-save")).to_have_count(0)

    def test_confirmation_waits_for_new_read_of_each_affected_group(self):
        self.new_event()
        self.el("#new-save").click()
        request, = self.sent("createEvent")
        self.receive("createResult", dict(ok=True, awaitingSync=True, operationId=request["operationId"],
                                          pendingGroups=["Exchange", "iCloud"], pendingFull=True,
                                          pendingSinceUtc="2026-12-21T06:01:00Z"))
        read = dict(group="Exchange", fullSuccessStartedUtc="2026-12-21T06:01:05Z",
                    fullSuccessUtc="2026-12-21T06:01:10Z")
        cloud = dict(read, group="iCloud")
        for group in [[], [dict(cloud, failed=True)], [dict(cloud, fullSuccessStartedUtc="2026-12-21T06:00:00Z")]]:
            self.receive("syncStatus", dict(sources=[read, *group]))
            self.assertTrue(self.page.evaluate("awaitingSync"))
        self.receive("syncStatus", dict(sources=[read, cloud]))
        self.assertFalse(self.page.evaluate("awaitingSync"))


if __name__ == "__main__":
    unittest.main()
