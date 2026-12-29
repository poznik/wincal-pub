"""Расширенный поиск на синтетической занятости, без запросов к календарям."""
import datetime as dt
import unittest

from playwright.sync_api import expect

if __package__:
    from . import test_day as day
else:
    import test_day as day


def busy(start, end, calendar=day.CALENDAR):
    return dict(startUtc=start + "+04:00", endUtc=end + "+04:00", calendarId=calendar["id"])


def settings(**values):
    return dict(timeSearch=dict(profile="work", profiles=dict(work=values)))


class TimeSearchTests(unittest.TestCase):
    setUpClass = classmethod(day.DayTests.setUpClass.__func__)
    setUp = day.DayTests.setUp
    tearDown = day.DayTests.tearDown
    receive = day.DayTests.receive
    sent = day.DayTests.sent
    state = day.DayTests.state

    def open(self, period="week", **profile):
        if profile:
            self.receive("settings", settings(**profile))
        self.el("[data-plan=advanced]").click()
        if period != "week":
            self.el(f"[data-period={period}]").click()
        return self.sent("requestBusy")[-1]

    def deliver(self, *intervals, request=None, **changes):
        request = request or self.sent("requestBusy")[-1]
        from_day = dt.date.fromisoformat(request["from"]) - dt.timedelta(days=1)
        to_day = dt.date.fromisoformat(request["to"]) + dt.timedelta(days=1)
        reply = dict(request, ok=True, freshUntilUtc="2026-12-21T06:05:00Z",
                     coveredFromUtc=f"{from_day}T21:00:00+04:00", coveredToUtc=f"{to_day}T03:00:00+04:00",
                     intervals=intervals)
        self.receive("busyIntervals", {**reply, **changes})

    def times(self):
        return self.el(".ts-slot strong").all_text_contents()

    def test_week_profile_preferences_and_custom_duration_reuse_data(self):
        req = self.open()
        self.assertEqual(("2026-12-21", "2026-12-27"), (req["from"], req["to"]))
        self.deliver()
        expect(self.el(".ts-slot")).to_have_count(3)
        self.el("#ts-more").click()
        expect(self.el(".ts-slot")).to_have_count(6)
        self.el("[data-duration=custom]").click()
        self.el("#ts-duration").fill("37")
        self.el("#ts-duration").press("Tab")
        self.el("#ts-preference").select_option("afternoon")
        self.assertTrue(all(int(t[:2]) >= 12 for t in self.times()))
        self.el("[data-profile=evening]").click()
        self.assertTrue(all(int(t[:2]) >= 18 for t in self.times()))
        self.el("[data-profile=personal]").click()
        self.el("[data-duration='45']").click()
        saved = self.sent("saveSettings")[-1]
        self.assertEqual(37, saved["timeSearch"]["profiles"]["work"]["duration"])
        self.assertEqual(45, saved["timeSearch"]["profiles"]["personal"]["duration"])
        self.assertEqual(1, len(self.sent("requestBusy")))
        self.assertFalse(self.sent("refresh"))
        self.page.reload()
        self.receive("settings", saved)
        self.state()
        self.open()
        expect(self.el("[data-profile=personal]")).to_have_attribute("aria-pressed", "true")
        expect(self.el("[data-duration='45']")).to_have_attribute("aria-pressed", "true")
        self.el("[data-profile=work]").click()
        expect(self.el("#ts-duration")).to_have_value("37")

    def test_day_selection_waits_for_current_snapshot_and_checks_buffers(self):
        req = self.open("tomorrow", duration=45, before=10, after=15, start=540, end=630)
        self.assertEqual(("2026-12-22", "2026-12-22"), (req["from"], req["to"]))
        self.deliver(busy("2026-12-22T08:30", "2026-12-22T09:05"),
                     busy("2026-12-22T10:15", "2026-12-22T10:45"))
        self.assertEqual(["09:15 — 10:00"], self.times())
        self.el(".ts-slot").press("Enter")
        self.assertEqual("2026-12-22", self.sent("selectDay")[-1]["date"])
        expect(self.el("#new-start")).to_have_value("09:15")
        self.el("#new-subject").fill("Время")
        late = dict(day.MEETING, startLocal="2026-12-22T10:14", endLocal="2026-12-22T11:00")
        self.receive("state", dict(calendars=[day.CALENDAR], events=[late], shownDate=req["from"]))
        self.el("#new-save").click()
        expect(self.el("#slot-warning")).to_contain_text("запасов")
        self.assertFalse(self.sent("createEvent"))
        self.state(dict(late, startLocal="2026-12-22T10:15"))
        self.el("#new-save").click()
        event, = self.sent("createEvent")
        self.assertEqual((True, 10, 15, []), (event["fromSearch"], event["before"], event["after"],
                                              event["excludedCalendarIds"]))
        self.assertEqual("2026-12-22T09:15:00", event["startLocal"])

    def test_busy_overlaps_lunch_rounded_start_and_free_block_ranking(self):
        self.open("today", duration=30, lunch=True, lunchStart=720, lunchEnd=780, end=900)
        self.deliver(busy("2026-12-21T10:00", "2026-12-21T10:31"),
                     busy("2026-12-21T10:12", "2026-12-21T10:30"),
                     busy("2026-12-21T10:30", "2026-12-21T11:00:01"),
                     busy("2026-12-21T14:30", "2026-12-21T17:00"))
        # Короткий промежуток предпочтительнее деления непрерывных 90 минут.
        self.assertEqual("11:30 — 12:00", self.times()[0])
        self.assertEqual(["11:30 — 12:00", "13:00 — 13:30", "14:00 — 14:30"], self.times())
        self.el("#ts-hours summary").click()
        self.el("#ts-lunch").uncheck()
        self.el("#ts-end").fill("12:00")
        self.el("[data-duration='45']").click()
        self.assertEqual(["11:15 — 12:00"], self.times())
        self.el("[data-weekday='1']").click()
        self.assertFalse(self.times())

    def test_buffers_across_midnight_and_coverage_edges(self):
        self.open("tomorrow", start=0, end=120, before=45, after=30, duration=60)
        self.deliver(busy("2026-12-21T23:15", "2026-12-21T23:50"),
                     busy("2026-12-22T02:15", "2026-12-22T03:00"))
        self.assertEqual(["00:45 — 01:45"], self.times())
        self.el("#ts-hours summary").click()
        self.el("#ts-after").fill("31")
        self.assertFalse(self.times())
        self.el("#ts-after").fill("30")
        self.state()
        self.deliver(coveredFromUtc="2026-12-22T00:16:00+04:00")
        self.assertFalse(self.times())
        self.state()
        self.deliver(coveredToUtc="2026-12-22T01:29:00+04:00")
        self.assertFalse(self.times())

    def test_hidden_calendars_exclusion_alert_and_explicit_save(self):
        self.receive("state", dict(calendars=[day.CALENDAR, day.HOME], events=[]))
        self.receive("settings", dict(hidden=[day.CALENDAR["id"]]))
        self.open("today")
        self.deliver(busy("2026-12-21T00:00", "2026-12-22T00:00"))
        self.assertFalse(self.times())
        self.el("#ts-scope summary").click()
        expect(self.el("#ts-calendars")).to_contain_text("скрыт")
        self.el("[data-group=Exchange]").uncheck()
        expect(self.el("#ts-excluded")).to_be_visible()
        self.assertTrue(self.times())
        self.el("[data-group=iCloud]").uncheck()
        self.assertFalse(self.times())
        self.el("[data-calendar='icloud:home']").check()
        search = self.sent("saveSettings")[-1]["timeSearch"]
        self.assertEqual([day.CALENDAR["id"]], search["profiles"][search["profile"]]["excludedCalendarIds"])
        self.el(".ts-slot").first.click()
        expect(self.el("#slot-warning")).to_contain_text("выбранного календаря")
        self.el("#new-subject").fill("Черновик")
        self.el("#new-save").click()
        self.assertEqual([day.CALENDAR["id"]], self.sent("createEvent")[0]["excludedCalendarIds"])
        self.assertFalse(self.sent("refresh"))

    def test_new_calendars_are_included_and_groups_show_mixed_status(self):
        self.receive("state", dict(calendars=[day.CALENDAR, day.HOME], events=[]))
        self.open("today", excludedCalendarIds=[day.HOME["id"]])
        self.el("#ts-scope summary").click()
        new = dict(day.HOME, id="icloud:new", name="Новое")
        self.receive("state", dict(calendars=[day.CALENDAR, day.HOME, new], events=[]))
        self.deliver(busy("2026-12-21T00:00", "2026-12-23T00:00", new))
        expect(self.el("[data-calendar='icloud:new']")).to_be_checked()
        expect(self.el("[data-group=iCloud]")).to_have_js_property("indeterminate", True)
        self.assertFalse(self.times())

    def test_custom_range_over_sent_window_and_stale_reply_rejected(self):
        old = self.open()
        self.el("[data-period=custom]").click()
        self.el("#ts-from").fill("2027-01-20")
        self.el("#ts-to").fill("2027-01-21")
        req = self.sent("requestBusy")[-1]
        self.assertEqual(("2027-01-20", "2027-01-21"), (req["from"], req["to"]))
        self.deliver(request=old)
        self.assertFalse(self.times())
        self.deliver(busy("2027-01-20T00:00", "2027-01-21T00:00"))
        expect(self.el(".ts-slot").first).to_contain_text("21 января 2027")
        self.el("#ts-to").fill("2027-04-20")
        self.assertFalse(self.times())
        expect(self.el("#ts-results")).to_contain_text("90 дней")
        self.assertEqual(req, self.sent("requestBusy")[-1])

    def test_partial_read_expiry_and_manual_recovery(self):
        self.open()
        self.deliver(ok=False, reason="partial")
        expect(self.el("#ts-results")).to_contain_text("Нет полных данных")
        self.el("#ts-results [data-plan=refresh]").click()
        self.assertEqual([None], self.sent("refresh"))
        self.receive("refreshDone", dict(ok=True))
        self.deliver(freshUntilUtc="2026-12-21T06:02:15Z")
        self.assertTrue(self.times())
        self.page.clock.fast_forward(16_000)
        self.assertFalse(self.times())
        expect(self.el("#ts-results")).to_contain_text("устареть")
        self.state()
        self.deliver(ok=False, reason="auth")
        expect(self.el("#ts-results [data-plan=accounts]")).to_be_visible()
        self.assertEqual([None], self.sent("refresh"))

    def test_distant_draft_waits_for_selected_day_instead_of_using_old_events(self):
        self.receive("state", dict(calendars=[day.CALENDAR], events=[], shownDate="2026-12-21"))
        self.open("custom")
        self.el("#ts-from").fill("2027-01-20")
        self.el("#ts-to").fill("2027-01-20")
        self.deliver()
        self.el(".ts-slot").first.click()
        self.el("#new-subject").fill("Дальняя дата")
        self.el("#new-save").click()
        self.assertFalse(self.sent("createEvent"))
        expect(self.el("#slot-warning")).to_contain_text("Загружаю")
        self.receive("state", dict(calendars=[day.CALENDAR], events=[], shownDate="2027-01-20"))
        self.el("#new-save").click()
        self.assertEqual("2027-01-20T09:00:00", self.sent("createEvent")[0]["startLocal"])

    def test_draft_after_privacy_keeps_original_buffers_and_selection(self):
        snapshot = dict(calendars=[day.CALENDAR, day.HOME], events=[])
        self.receive("state", snapshot)
        self.open("today", before=25, after=10, excludedCalendarIds=[day.HOME["id"]])
        self.deliver()
        self.el(".ts-slot").first.click()
        self.el("#new-subject").fill("Личный блок")
        self.receive("privacy", dict(mode="busy"))
        expect(self.el("#new-overlay")).to_be_hidden()
        self.receive("state", snapshot)
        self.receive("privacy", dict(mode="normal"))
        self.receive("state", snapshot)
        expect(self.el("#new-subject")).to_have_value("Личный блок")
        self.el("#new-save").click()
        saved, = self.sent("createEvent")
        self.assertEqual((25, 10, [day.HOME["id"]]),
                         (saved["before"], saved["after"], saved["excludedCalendarIds"]))

    def test_copy_only_the_shown_times_and_zone_and_report_denied_access(self):
        self.page.evaluate("""Object.defineProperty(navigator,'clipboard',{value:{
            async writeText(text) { if (window.deny) throw Error(); window.copied = text; }
        }})""")
        self.open()
        self.deliver()
        self.el("#ts-copy").click()
        text = self.page.evaluate("window.copied")
        self.assertIn("Etc/GMT-4", text)
        self.assertEqual(3, text.count("UTC+04:00"))
        self.assertNotIn(day.MEETING["subject"], text)
        self.assertNotIn(day.CALENDAR["name"], text)
        self.page.evaluate("window.deny = true")
        self.el("#ts-copy").click()
        expect(self.el("#toast")).to_contain_text("Не удалось скопировать")
        self.assertFalse(self.sent("createEvent") or self.sent("respond"))

    def test_privacy_and_account_change_close_search_and_ignore_old_response(self):
        old = self.open()
        self.receive("privacy", dict(mode="maximum"))
        self.deliver(request=old)
        expect(self.el("#time-search, [data-plan=advanced]")).to_have_count(0)
        self.receive("privacy", dict(mode="normal"))
        self.state()
        next_request = self.open()
        self.deliver(request=old)
        self.assertFalse(self.times())
        self.receive("resetSession", {})
        self.deliver(request=next_request)
        expect(self.el("#time-search")).to_have_count(0)

    def test_second_monitor_dark_compact_keyboard_and_limits(self):
        self.page.set_viewport_size(dict(width=983, height=510))
        self.receive("theme", dict(dark=True))
        self.el("[data-view=monitor]").click()
        self.el("#monitor-find").click()
        self.open("custom")
        self.deliver()
        self.el("#ts-hours summary").press("Enter")
        self.el("#ts-before").fill("181")
        expect(self.el("#ts-results")).to_contain_text("180 минут")
        self.el("#ts-before").fill("180")
        self.el("[data-duration=custom]").click()
        self.el("#ts-duration").fill("721")
        expect(self.el("#ts-results")).to_contain_text("720 минут")
        self.el("#ts-duration").fill("5")
        expect(self.el(".ts-slot").first).to_be_visible()
        self.assertTrue(self.el("#panel-scroll").evaluate("el => el.scrollWidth <= el.clientWidth"))
        self.page.keyboard.press("Escape")
        expect(self.el("[data-plan=advanced]")).to_be_visible()
        self.assertFalse(self.sent("refresh"))

    def test_nonexistent_and_ambiguous_clocks_never_become_suggestions(self):
        berlin = self.browser.new_page(offline=True, locale="ru-RU", timezone_id="Europe/Berlin")
        self.addCleanup(berlin.close)
        berlin.goto(day.PAGE.as_uri())
        valid = berlin.evaluate("""() => ['2027-03-28', '2027-10-31'].map(d => {
            const day = parseLocal(d);
            return [[90, 105], [120, 150], [90, 210], [180, 210]]
                .map(([a,b]) => timeSearch.validTimes(day,a,b));
        })""")
        self.assertEqual([[True, False, False, True]] * 2, valid)


if __name__ == "__main__":
    unittest.main()
