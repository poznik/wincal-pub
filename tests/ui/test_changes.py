"""Лента проверяется на вымышленных ответах приложения, без сети и записи календарей."""
import unittest

from playwright.sync_api import expect

if __package__:
    from . import test_day as day
else:
    import test_day as day


def row(key="r", kind="added", at="09:30", **extra):
    item = dict(id=key, detectedUtc=f"2026-12-21T{at}:00+04:00", kinds=[kind], seen=False, after=day.MEETING)
    return dict(item, **extra)


class ChangeTests(unittest.TestCase):
    setUpClass = classmethod(day.DayTests.setUpClass.__func__)
    setUp = day.DayTests.setUp
    tearDown = day.DayTests.tearDown
    receive = day.DayTests.receive
    state = day.DayTests.state
    sent = day.DayTests.sent

    def feed(self, *rows, **details):
        self.receive("changes", dict(session="cal", entries=rows, baselineUtc="2026-12-15T05:30:00Z", **details))

    def open(self):
        self.el("#open-changes").click()
        return self.el("#changes-list")

    def test_only_visible_versions_are_marked_seen(self):
        self.feed(row(), row("seen", seen=True), row("early", at="08:30"))
        expect(self.el("#changes-count")).to_have_text("2")
        view = self.open()
        expect(view.locator(".change-card")).to_have_count(2)
        self.el("#changes-unseen").click()
        expect(view.locator(".change-card")).to_have_count(1)
        self.el("#changes-seen").click()
        expect(self.el("#changes-seen")).to_be_disabled()
        self.assertEqual([dict(session="cal", ids=["r"])], self.sent("markChangesSeen"))
        self.feed(row("updated"), row("early", at="08:30"))
        expect(self.el("#changes-count")).to_have_text("2")
        expect(view.locator(".change-more")).to_be_visible()
        view.locator(".change-more").click()
        expect(view.locator(".change-card")).to_have_count(2)
        expect(self.el("#changes-seen")).to_be_enabled()

    def test_morning_hour_away_today_week_and_partial(self):
        self.feed(row(), row("boundary", at="09:00"), row("early", at="08:30"),
                  row("old", detectedUtc="2026-12-20T07:35:00Z"),
                  awayUtc="2026-12-21T05:00:00Z", partial=True)
        view = self.open()
        expect(view).to_contain_text("Часть календарей")
        for period, n in [("morning", 2), ("hour", 1), ("today", 3), ("away", 2), ("week", 4)]:
            view.locator(f".change-periods [data-period={period}]").click()
            expect(view.locator(".change-card")).to_have_count(n)
        self.assertFalse(self.sent("markChangesSeen"))

    def test_shows_previous_time_and_location_and_escapes_text(self):
        old = dict(day.MEETING, startLocal="2026-12-21T08:30:00", location="Кабинет", subject="Утро")
        new = dict(day.MEETING, subject="<script>title()</script>", location="Онлайн")
        self.feed(row(before=old, after=new, kinds=["moved", "subject", "location"], mine=True))
        view = self.open()
        for text in ["Перенесено", "08:30", "Кабинет → Онлайн", "Ваше действие", "Утро", "<script>title()"]:
            expect(view).to_contain_text(text)
        expect(view.locator("script")).to_have_count(0)

    def test_hidden_and_private_conflicts_do_not_disclose_names_or_links(self):
        self.receive("settings", dict(hidden=[day.HOME["id"]]))
        other = dict(day.MEETING, id="b", subject="Гость", calendarId=day.HOME["id"])
        self.feed(row(kind="conflict", related=other, overlapMinutes=20),
                  row("priv", after=dict(day.MEETING, subject="Личный приём", private=True)))
        view = self.open()
        expect(view).to_contain_text("Пересечение · 20 мин")
        expect(view).not_to_contain_text("Гость")
        expect(view).not_to_contain_text("Личный приём")
        expect(view.locator("[data-change-open]")).to_have_count(1)

    def test_cancellation_and_missing_stay_distinct_without_broken_links(self):
        self.feed(row(kind="cancelled", before=day.MEETING, after=None),
                  row("absent", "missing", before=day.MEETING, after=None))
        view = self.open()
        expect(view).to_contain_text("Отменено")
        expect(view).to_contain_text("Больше нет в календаре")
        expect(view.locator("[data-change-open]")).to_have_count(0)
        view.locator(".change-periods [data-period=away]").click()
        expect(view).to_contain_text("Ещё не было длительного перерыва")

    def test_navigation_uses_current_date_and_restores_filter(self):
        far = dict(day.MEETING, startLocal="2027-01-20T13:00:00", endLocal="2027-01-20T14:00:00")
        self.receive("state", dict(calendars=[day.CALENDAR], events=[], shownDate="2026-12-21"))
        self.feed(row(after=dict(day.MEETING, currentStartLocal=far["startLocal"])))
        view = self.open()
        view.locator("[data-period=hour]").click()
        view.locator("[data-change-open]").press("Enter")
        self.assertEqual("2027-01-20", self.sent("selectDay")[-1]["date"])
        self.receive("state", dict(calendars=[day.CALENDAR], events=[far], shownDate="2027-01-20"))
        expect(self.el(".insp-title")).to_have_text(day.MEETING["subject"])
        self.el("[data-plan=changes]").click()
        expect(view.locator("[data-period=hour]")).to_have_attribute("aria-pressed", "true")

    def test_privacy_and_account_change_remove_history(self):
        self.feed(row(after=dict(day.MEETING, subject="Закрытая тема")))
        self.open()
        self.receive("privacy", dict(mode="maximum"))
        self.feed(row())
        expect(self.el("#open-changes")).to_be_hidden()
        self.assertNotIn("Закрытая тема", self.page.content())
        self.receive("privacy", dict(mode="normal"))
        self.state(day.MEETING)
        expect(self.el("#changes-count")).to_be_empty()
        self.feed(row(after=dict(day.MEETING, subject="Закрытая тема")))
        self.open()
        self.receive("resetSession", {})
        expect(self.el("#changes-count")).to_be_empty()
        self.assertNotIn("Закрытая тема", self.page.content())

    def test_monitor_small_window_and_initial_baseline(self):
        self.page.set_viewport_size(dict(width=983, height=510))
        self.receive("settings", dict(secondMonitor=True))
        self.receive("theme", dict(dark=True))
        self.feed()
        view = self.open()
        expect(view).to_contain_text("За этот период изменений нет")
        self.feed(row(), storageWarning=True)
        expect(view.locator(".change-card")).to_be_in_viewport()
        expect(view).to_contain_text("Не удалось сохранить")
        expect(self.el("#monitor-strip")).to_be_visible()
        self.assertFalse(self.sent("refresh") or self.sent("saveSettings"))

    def test_toolbar_leaves_room_for_both_counters(self):
        self.receive("settings", dict(secondMonitor=True))
        self.receive("state", dict(calendars=[dict(day.CALENDAR, pending=125)], events=[]))
        self.feed(*(row(str(i)) for i in range(110)))
        for width in [983, 1100, 1211, 1280, 1381, 1440]:
            self.page.set_viewport_size(dict(width=width, height=800))
            right = self.el("#open-changes").evaluate("e => e.getBoundingClientRect().right")
            self.assertLess(right, self.el(".toolbar .segmented").bounding_box()["x"], width)
