"""Автономная неделя. Синтетический снимок, фиксированные часы, сеть отключена."""
import datetime as dt
import unittest

from playwright.sync_api import expect

if __package__:
    from . import test_day as day
else:
    import test_day as day


def intervals(*pairs):
    return [dict(start=a, end=b, minutes=b - a) for a, b in pairs]


def sample(date="2026-12-21"):
    start = dt.date.fromisoformat(date)
    monday = start - dt.timedelta(days=start.weekday())
    days = [dict(date=str(monday + dt.timedelta(days=i)), freshUntilUtc="2026-12-21T06:05:00Z",
                 dayMinutes=1440, work=intervals((540, 1080)) if i < 5 else [], busy=[], exchange=[],
                 iCloud=[], conflicts=[], dense=[], outside=[], free=[], busyMinutes=0, meetingCount=0,
                 conflictMinutes=0, outsideMinutes=0, freeMinutes=0, longestFreeMinutes=0)
            for i in range(7)]
    days[0].update(busy=intervals((600, 660), (780, 930)), exchange=intervals((600, 660), (780, 885)),
                   iCloud=intervals((840, 930)), conflicts=intervals((840, 885)), conflictMinutes=45,
                   free=intervals((675, 750), (945, 1080)), meetingCount=3, busyMinutes=210)
    days[1].update(busy=intervals((540, 690)), exchange=intervals((540, 690)), dense=intervals((540, 690)),
                   free=intervals((720, 780), (840, 1080)), meetingCount=4, busyMinutes=150)
    days[2].update(busy=intervals((540, 600), (960, 1020)), exchange=intervals((540, 600)),
                   iCloud=intervals((960, 1020)), free=intervals((615, 945)), meetingCount=2, busyMinutes=120)
    days[3].update(busy=intervals((1020, 1155)), iCloud=intervals((1020, 1155)),
                   outside=intervals((1080, 1155)), outsideMinutes=75,
                   free=intervals((540, 720), (810, 1005)), meetingCount=1, busyMinutes=135)
    days[4].update(free=intervals((540, 1080)))
    days[5].update(busy=intervals((600, 705)), iCloud=intervals((600, 705)), outside=intervals((600, 705)),
                   outsideMinutes=105, meetingCount=1, busyMinutes=105)
    totals = dict(busyMinutes=720, meetingCount=11, conflictMinutes=45, outsideMinutes=180,
                  freeMinutes=1755, longestFreeMinutes=540, completeDays=7, staleDays=0)
    return dict(ok=True, masked=False, days=days, duration=45, before=15, after=10,
                summary=totals, to=days[-1]["date"], **{"from": days[0]["date"]})


class WeekTests(unittest.TestCase):
    setUpClass = classmethod(day.DayTests.setUpClass.__func__)
    setUp = day.DayTests.setUp
    tearDown = day.DayTests.tearDown
    state = day.DayTests.state
    sent = day.DayTests.sent
    receive = day.DayTests.receive

    def open_week(self):
        self.el("#view-week").click()
        return self.sent("requestWeek")[-1]

    def report(self, request=None, **fields):
        request = request or self.sent("requestWeek")[-1]
        data = {**sample(request["date"]), "requestId": request["requestId"], **fields}
        self.receive("weekReport", data)

    def test_week_uses_full_report_instead_of_current_view(self):
        self.receive("settings", dict(hidden=[day.CALENDAR["id"]]))
        self.assertEqual("2026-12-21", self.open_week()["date"])
        self.report()
        expect(self.el(".week-date")).to_have_count(7)
        expect(self.el(".week-column")).to_have_count(7)
        expect(self.el(".week-date[aria-current=date]")).to_have_attribute("data-date", "2026-12-21")
        for layer in ("exchange", "iCloud", "conflicts", "dense", "outside"):
            expect(self.el(".week-block.wk-" + layer).first).to_be_visible()
        expect(self.el(".week-stat b")).to_have_text(["12 ч", "11", "45 мин", "3 ч", "8"])
        expect(self.el("#week-day-0")).to_have_attribute("title",
            "понедельник, 21 декабря 2026 г.\nЗанято 3 ч 30 мин\nВстречи — 3\n"
            "Свободные окна — 2\nПересечения — 45 мин\nВне графика — 0 мин")
        self.assertNotIn(day.MEETING["subject"], self.el("#week-view").inner_html())
        self.el("#week-min-90").click()
        expect(self.el("#week-min-90")).to_be_focused()
        expect(self.el(".week-slot")).to_have_count(6)
        expect(self.el(".week-stat b").last).to_have_text("6")
        self.assertEqual(len(self.sent("requestWeek")), 1)

    def test_navigate_year_boundary_and_ignore_late_or_cancelled_report(self):
        old = self.open_week()
        self.el("#week-next").press("Enter")
        current = self.sent("requestWeek")[-1]
        self.assertEqual(current["date"], "2026-12-28")
        self.assertEqual(self.sent("cancelWeek")[-1]["requestId"], old["requestId"])
        self.report(old)
        expect(self.el(".week-loading")).to_be_visible()
        self.report(current)
        expect(self.el("#week-next")).to_be_focused()
        expect(self.el(".week-head h2")).to_have_text("28 декабря 2026 г. — 3 января 2027 г.")
        expect(self.el(".week-date").last).to_have_attribute("data-date", "2027-01-03")
        self.el("#week-prev").click()
        self.assertEqual(self.sent("requestWeek")[-1]["date"], "2026-12-21")
        self.el("#week-next").click()
        self.el("#week-today").click()
        self.assertEqual(self.sent("requestWeek")[-1]["date"], "2026-12-21")
        self.el("[data-view=year]").click()
        self.report()
        expect(self.el("#year-view")).to_be_visible()
        expect(self.el("#week-view")).to_be_empty()
        self.assertEqual(self.sent("saveSettings"), [])

    def test_keyboard_day_and_busy_block_open_day_without_creation(self):
        self.open_week()
        self.report()
        self.el("#week-day-0").press("ArrowRight")
        expect(self.el("#week-day-1")).to_be_focused()
        self.page.keyboard.press("Enter")
        self.assertEqual(self.sent("selectDay")[-1]["date"], "2026-12-22")
        expect(self.el(".day-head")).to_be_visible()
        self.open_week()
        self.report()
        self.el(".week-block.wk-iCloud").nth(1).click()
        self.assertEqual(self.sent("selectDay")[-1]["date"], "2026-12-23")
        expect(self.el("#new-overlay")).to_be_hidden()
        self.assertEqual(self.sent("createEvent"), [])

    def test_free_slot_opens_draft_with_profile_and_no_excluded_calendars(self):
        self.open_week()
        self.report()
        self.el("#week-slot-2026-12-21-675").press("Enter")
        expect(self.el("#new-start")).to_have_value("11:15")
        expect(self.el("#new-end")).to_have_value("12:00")
        self.assertEqual(self.sent("createEvent"), [])
        self.el("#new-subject").fill("Планы")
        self.el("#new-save").click()
        request, = self.sent("createEvent")
        self.assertTrue(request["fromSearch"])
        self.assertEqual((request["before"], request["after"], request["excludedCalendarIds"]), (15, 10, []))
        self.assertEqual(request["startLocal"], "2026-12-21T11:15:00")

    def test_profile_duration_is_bounded_by_selected_window(self):
        self.open_week()
        self.report(duration=180)
        self.el("#week-slot-2026-12-22-720").click()
        self.assertEqual(self.sent("selectDay")[-1]["date"], "2026-12-22")
        expect(self.el("#new-start")).to_have_value("12:00")
        expect(self.el("#new-end")).to_have_value("13:00")
        self.assertFalse(self.sent("createEvent"))
        self.page.keyboard.press("Escape")
        self.assertFalse(self.sent("createEvent"))

    def test_unavailable_days_stale_windows_and_expiry(self):
        self.open_week()
        days = sample()["days"]
        for i, why in enumerate(("auth", "partial", "outside", "stale", "loading")):
            days[i].update(reason=why)
        self.report(days=days)
        expect(self.el(".week-issue")).to_have_text(
            ["Нужен вход", "Не всё загружено", "Вне периода", "Устарело", "Загрузка…"])
        expect(self.el(".week-slot")).to_have_count(0)
        expect(self.el(".wk-old")).to_have_count(2)
        self.el("#week-refresh").click()
        self.assertEqual(len(self.sent("refresh")), 1)
        self.state(day.MEETING)
        self.report()
        expect(self.el(".week-slot")).to_have_count(8)
        self.page.clock.fast_forward(180000)
        expect(self.el(".week-slot")).to_have_count(0)
        expect(self.el(".week-issue")).to_have_count(7)
        expect(self.el("#week-refresh")).to_be_visible()

    def test_stale_click_checks_clock_even_when_timer_did_not_fire(self):
        self.open_week()
        self.report()
        self.page.evaluate("""() => {
            const now = Date.now()
            Date.now = () => now + 180000
            document.querySelector('.week-slot').click()
        }""")
        expect(self.el(".week-slot")).to_have_count(0)
        expect(self.el("#new-overlay")).to_be_hidden()
        self.assertFalse(self.sent("createEvent"))

    def test_sliding_start_within_fresh_window(self):
        self.state()
        self.open_week()
        days = sample()["days"]
        days[0].update(busy=[], exchange=[], iCloud=[], conflicts=[], free=intervals((600, 690)))
        self.report(days=days)
        button = self.el("#week-slot-2026-12-21-600")
        expect(button).to_contain_text("10:15–11:30")
        self.el("#week-min-90").click()
        expect(button).to_have_count(0)
        self.el("#week-min-60").click()
        button.click()
        expect(self.el("#new-start")).to_have_value("10:15")
        expect(self.el("#new-end")).to_have_value("11:00")
        self.assertFalse(self.sent("createEvent"))

    def test_click_advances_to_next_quarter_if_start_passed_before_timer(self):
        self.state()
        self.open_week()
        days = sample()["days"]
        days[0].update(busy=[], exchange=[], iCloud=[], conflicts=[], free=intervals((615, 690)),
                       freshUntilUtc="2026-12-21T06:17:00Z")
        self.page.clock.fast_forward(12 * 60000)
        self.report(days=days)
        slot = self.el("#week-slot-2026-12-21-615")
        expect(slot).to_contain_text("10:15–11:30")
        slot.evaluate("""el => {
            const now = Date.now()
            Date.now = () => now + 60001
            el.click()
        }""")
        expect(self.el("#new-start")).to_have_value("10:30")
        expect(self.el("#new-end")).to_have_value("11:15")
        self.assertFalse(self.sent("createEvent"))

    def test_refresh_preserves_focus_scroll_and_rejects_pending_click(self):
        self.page.set_viewport_size(dict(width=983, height=510))
        self.open_week()
        days = sample()["days"]
        days[6].update(busy=intervals((0, 1440)), exchange=intervals((0, 1440)), busyMinutes=1440)
        self.report(days=days)
        slot = self.el("#week-slot-2026-12-21-945")
        slot.focus()
        self.el("#week-view").evaluate("el => el.scrollTop = 90")
        self.state(day.MEETING)
        slot.evaluate("el => el.click()")
        expect(self.el("#new-overlay")).to_be_hidden()
        self.report(days=days)
        expect(slot).to_be_focused()
        self.assertEqual(self.el("#week-view").evaluate("el => el.scrollTop"), 90)
        self.state(day.MEETING)
        days[0].update(free=[])
        self.report(days=days)
        expect(self.el("#week-day-0")).to_be_focused()

    def test_privacy_discards_details_hides_sources_and_prevents_writes(self):
        original = self.open_week()
        self.report()
        for mode in ("personal", "busy", "maximum"):
            self.receive("privacy", dict(mode=mode))
            self.report(original)
            expect(self.el(".week-slot")).to_have_count(0)
            self.report(masked=True)
            expect(self.el(".week-block.wk-busy").first).to_be_visible()
            expect(self.el(".week-slot, .week-filter")).to_have_count(0)
            html = self.el("#week-view").inner_html()
            for label in ("Exchange", "iCloud", "Встречи", "окна", "Вне графика", "Пересечения"):
                self.assertNotIn(label, html)
        self.receive("privacy", dict(mode="normal"))
        self.report()
        expect(self.el(".week-slot")).to_have_count(8)
        self.state(day.MEETING)
        previous = self.sent("requestWeek")[-1]
        self.receive("resetSession", {})
        self.assertIn({"requestId": previous["requestId"]}, self.sent("cancelWeek"))
        self.report(previous)
        expect(self.el(".week-slot")).to_have_count(0)
        self.assertFalse(self.sent("createEvent"))

    def test_empty_or_mismatched_response_does_not_imply_free_time(self):
        self.open_week()
        self.report(ok=False)
        expect(self.el("#week-refresh")).to_be_visible()
        self.state()
        self.report(days=sample("2026-12-30")["days"])
        expect(self.el("#week-refresh")).to_be_visible()
        expect(self.el(".week-slot")).to_have_count(0)
        self.state()
        days = sample()["days"]
        for d in days:
            d.update(reason="outside", busyMinutes=0)
        self.report(days=days, summary=dict(sample()["summary"], busyMinutes=0))
        expect(self.el(".week-stat b")).to_have_text(["—"] * 5)
        expect(self.el(".week-slot")).to_have_count(0)

    def test_themes_widths_and_switching_from_second_monitor(self):
        self.receive("settings", dict(secondMonitor=True))
        self.open_week()
        self.report()
        expect(self.el("#monitor-strip")).to_be_hidden()
        expect(self.el(".inspector")).to_be_hidden()
        expect(self.el(".grid-scroll")).to_be_hidden()
        for dark in (True, False):
            self.receive("theme", dict(dark=dark))
            for w, h in ((983, 510), (1100, 660), (1480, 960)):
                self.page.set_viewport_size(dict(width=w, height=h))
                # Боковая панель адаптируется в обработчике matchMedia.
                self.page.wait_for_function(
                    "small => document.querySelector('#window').classList.contains('collapsed') === small",
                    arg=w <= 1099, polling=10)
                self.assertTrue(self.el("#week-view").evaluate("el => el.scrollWidth <= el.clientWidth"))
                self.assertEqual(self.el(".week-slot,.week-date").evaluate_all(
                    "els => els.filter(el => el.scrollWidth > el.clientWidth + 1).map(el => el.id)"), [])
                expect(self.el(".week-date").last).to_be_in_viewport()
        self.assertFalse(self.sent("saveSettings"))
        self.el("[data-view=monitor]").click()
        expect(self.el("#monitor-strip")).to_be_visible()
        expect(self.el("#week-view")).to_be_empty()


if __name__ == "__main__":
    unittest.main()
