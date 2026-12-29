"""Поиск по снимку без доступа к сети и профилю Windows."""
import unittest
from playwright.sync_api import expect

if __package__:
    from . import test_day as day
else:
    import test_day as day


class SearchTests(unittest.TestCase):
    setUpClass = classmethod(day.DayTests.setUpClass.__func__)
    setUp = day.DayTests.setUp
    tearDown = day.DayTests.tearDown
    receive = day.DayTests.receive
    state = day.DayTests.state
    sent = day.DayTests.sent

    def start(self):
        self.page.keyboard.press("Control+k")
        expect(self.el("#search-query")).to_be_focused()
        return self.sent("searchMeetings")[-1]

    def type_query(self, value):
        self.el("#search-query").fill(value)
        self.page.clock.fast_forward(170)
        return self.sent("searchMeetings")[-1]

    def result(self, *rows, **fields):
        data = dict(requestId=self.sent("searchMeetings")[-1]["requestId"], ok=True,
                    total=len(rows), items=rows, partial=False,
                    fromLocal="2026-12-14T00:00:00", toLocal="2027-03-22T00:00:00")
        self.receive("searchResults", {**data, **fields})

    def test_debounce_empty_coverage_and_no_refresh(self):
        initial = self.start()
        self.assertEqual("", initial["query"])
        self.assertFalse(initial["includeHidden"])
        self.result(message="Введи тему")
        expect(self.el("#search-empty")).to_contain_text("участников")
        expect(self.el("#search-range")).to_contain_text("21 мар")
        self.el("#search-query").fill("Те")
        self.page.clock.fast_forward(100)
        self.el("#search-query").fill("Тема")
        self.page.clock.fast_forward(120)
        self.assertEqual(1, len(self.sent("searchMeetings")))
        self.page.clock.fast_forward(50)
        self.assertEqual("Тема", self.sent("searchMeetings")[-1]["query"])
        self.result(partial=True, coverage=[dict(source="iCloud", partial=True)])
        expect(self.el("#search-range")).to_contain_text("неполные")
        self.assertIn("iCloud", self.el("#search-range").get_attribute("title"))
        expect(self.el("#search-empty")).to_contain_text("Совпадений нет")
        self.assertFalse(self.sent("refresh") or self.sent("saveSettings"))

    def test_jumps_to_precise_instance_in_hidden_calendar_offscreen(self):
        hidden = dict(day.MEETING, id="far", calendarId=day.HOME["id"], subject="Занятие",
                      startLocal="2027-02-02T09:30:00", endLocal="2027-02-02T10:00:00")
        self.receive("settings", dict(hidden=[day.HOME["id"]]))
        self.receive("state", dict(calendars=[day.CALENDAR, day.HOME], events=[day.MEETING], shownDate="2026-12-21"))
        self.el("#view-week").click()
        self.start()
        self.type_query("встреча")
        self.el("#search-hidden").check()
        self.assertTrue(self.sent("searchMeetings")[-1]["includeHidden"])
        self.result(day.MEETING, dict(hidden, hidden=True, organizer="Иван", matchedFields=["Участники"]))
        expect(self.el(".search-date")).to_have_count(2)
        expect(self.el("#search-row-1")).to_contain_text("Скрытый")
        expect(self.el("#search-row-1")).to_contain_text("Дом · Иван")
        self.page.keyboard.press("ArrowDown")
        expect(self.el("#search-row-1")).to_have_attribute("aria-selected", "true")
        self.page.keyboard.press("Enter")
        self.assertEqual("2027-02-02", self.sent("selectDay")[-1]["date"])
        expect(self.el("#view-day")).to_have_attribute("aria-pressed", "true")
        self.receive("state", dict(calendars=[day.CALENDAR, day.HOME], events=[hidden], shownDate="2027-02-02"))
        expect(self.el("#events .ev.selected")).to_contain_text("Занятие")
        self.assertFalse(self.sent("saveSettings"))
        self.assertEqual([day.HOME["id"]], self.page.evaluate("settings.hidden"))

    def test_escaped_results_and_late_answers(self):
        initial = self.start()
        self.type_query("<b>")
        self.result(dict(day.MEETING, subject="<b>Тема</b>", organizer="<img src=x>", matchedFields=["Описание"]))
        self.result(dict(day.MEETING, subject="Старое"), requestId=initial["requestId"])
        expect(self.el("#search-row-0")).to_contain_text("<b>Тема</b>")
        expect(self.el("#search-list b,#search-list img")).to_have_count(0)
        self.assertEqual(initial["requestId"], self.sent("cancelSearch")[0]["requestId"])
        self.el("#search-row-0").click()
        expect(self.el("#events .ev.selected")).to_be_visible()

    def test_filters_reopen_and_cancel_from_monitor(self):
        self.receive("settings", dict(secondMonitor=True))
        self.el("#open-search").click()
        self.type_query("Работа")
        for value in ["upcoming", "past"]:
            self.el(f"#search-dialog [data-filter={value}]").click()
            self.assertEqual(value, self.sent("searchMeetings")[-1]["filter"])
        self.page.keyboard.press("Escape")
        expect(self.el("#search-dialog")).to_be_hidden()
        self.result(dict(day.MEETING, subject="Поздняя встреча"))
        self.assertNotIn("Поздняя встреча", self.page.content())
        q = self.start()
        self.assertEqual(("Работа", "past"), (q["query"], q["filter"]))
        self.el("#search-clear").click()
        self.assertEqual("", self.sent("searchMeetings")[-1]["query"])
        self.el("#search-close").click()
        expect(self.el("#view-monitor")).to_have_attribute("aria-pressed", "true")

    def test_paging_and_fresh_snapshot_keeps_selection(self):
        self.start()
        self.assertEqual(40, self.type_query("поиск")["limit"])
        rows = [dict(day.MEETING, id=str(n), subject=f"Тема {n}") for n in range(45)]
        self.result(*rows[:40], total=45)
        expect(self.el("#search-count")).to_have_text("40 из 45")
        self.el("#search-more").click()
        self.assertEqual(80, self.sent("searchMeetings")[-1]["limit"])
        self.result(*rows)
        expect(self.el("#search-more")).to_be_hidden()
        expect(self.el("#search-row-40")).to_be_in_viewport()
        previous = self.sent("searchMeetings")[-1]
        self.state(day.MEETING)
        self.assertNotEqual(previous, self.sent("searchMeetings")[-1])
        self.result(*rows[1:])
        expect(self.el("#search-row-39")).to_have_attribute("aria-selected", "true")
        expect(self.el("#search-query")).to_be_focused()
        self.page.keyboard.press("ArrowUp")
        expect(self.el("#search-row-38")).to_have_attribute("aria-selected", "true")

    def test_privacy_and_session_wipe_input_and_data(self):
        for kind in ["privacy", "resetSession"]:
            self.start()
            self.type_query("Личный запрос")
            self.el("#search-hidden").check()
            self.result(dict(day.MEETING, subject="Секрет"))
            self.receive(kind, dict(mode="personal"))
            self.result(dict(day.MEETING, subject="Секрет"))
            expect(self.el("#search-query")).to_have_value("")
            expect(self.el("#search-hidden")).not_to_be_checked()
            expect(self.el("#search-dialog")).to_be_hidden()
            self.assertNotIn("Секрет", self.page.content())
            if kind == "privacy":
                expect(self.el("#open-search")).to_be_hidden()
                self.page.keyboard.press("Control+k")
                expect(self.el("#search-dialog")).to_be_hidden()
                self.receive(kind, dict(mode="normal"))
                self.state(day.MEETING)

    def test_removed_match_does_not_select_an_offscreen_result(self):
        self.page.set_viewport_size(dict(width=983, height=510))
        self.start()
        self.type_query("встреча")
        rows = [dict(day.MEETING, id=str(n)) for n in range(40)]
        self.result(*rows)
        for _ in range(25):
            self.page.keyboard.press("ArrowDown")
        self.state(day.MEETING)
        self.result(*rows[:25], *rows[26:])
        row = self.el("#search-row-25")
        expect(row).to_have_attribute("aria-selected", "true")
        expect(row).to_be_in_viewport()

    def test_draft_does_not_open_search(self):
        day.DayTests.new_event(self)
        self.page.keyboard.press("Control+k")
        self.assertFalse(self.sent("searchMeetings"))
        expect(self.el("#new-subject")).to_have_value("Черновик")

    def test_ctrl_k_closes_context_menu_and_calendar_drawer(self):
        self.el("#events .ev").click(button="right")
        expect(self.el("#event-menu")).to_be_visible()
        self.start()
        self.page.keyboard.press("Escape")
        expect(self.el("#event-menu")).to_be_hidden()
        self.page.set_viewport_size(dict(width=983, height=510))
        self.el("#toggle-sidebar").click()
        expect(self.el(".sidebar")).to_be_visible()
        self.start()
        self.result(day.MEETING)
        self.page.keyboard.press("Enter")
        expect(self.el(".sidebar")).to_be_hidden()

    def test_alert_control_hidden_when_notifications_are_muted(self):
        future = dict(day.MEETING, startLocal="2026-12-21T11:00:00", endLocal="2026-12-21T12:00:00")
        self.state(future)
        button = self.el('[data-plan="remind"]')
        expect(button).to_be_visible()
        self.receive("settings", dict(notificationMode="off"))
        expect(button).to_have_count(0)
        self.receive("settings", dict(notificationMode="windows", mutedCalendarIds=[day.CALENDAR["id"]]))
        expect(button).to_have_count(0)
        self.receive("settings", dict(mutedCalendarIds=[]))
        expect(button).to_be_visible()
        self.assertFalse(self.sent("localReminder"))
