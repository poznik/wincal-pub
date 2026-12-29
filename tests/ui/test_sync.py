"""Панель синхронизации, только локальные сообщения в изолированном Chromium."""
import unittest

from playwright.sync_api import expect
import test_day as day


NOW = "2026-12-21T06:02:00Z"
FULL = dict(startedUtc="2026-12-21T05:51:50Z", successUtc="2026-12-21T05:52:00Z",
            fromUtc="2026-12-14T05:51:50Z", toUtc="2027-03-21T05:51:50Z")
NEAR = dict(startedUtc="2026-12-21T06:01:59Z", successUtc=NOW,
            fromUtc="2026-12-20T06:01:59Z", toUtc="2026-12-23T06:01:59Z")
WORK = dict(group="Exchange", shownDate="2026-12-21", lastAttemptUtc=NEAR["startedUtc"],
            nextAttemptUtc="2026-12-21T06:03:00Z", lastSuccessUtc=NOW, daySuccessUtc=NOW,
            lastSuccessStartedUtc=NEAR["startedUtc"], fullSuccessUtc=FULL["successUtc"],
            fullSuccessStartedUtc=FULL["startedUtc"], full=FULL, near=NEAR,
            calendars=[dict(name="Работа", canCreate=True, canEdit=True, canDelete=True, dayCount=1, count=18)])


class SyncTests(unittest.TestCase):
    setUpClass = classmethod(day.DayTests.setUpClass.__func__)
    setUp = day.DayTests.setUp
    tearDown = day.DayTests.tearDown
    receive = day.DayTests.receive
    sent = day.DayTests.sent
    state = day.DayTests.state

    def status(self, *sources):
        self.receive("syncStatus", dict(sources=sources))

    def test_partial_report_keeps_other_calendar_and_recovers(self):
        cloud = dict(WORK, group="iCloud", failed=True, problem="Incomplete", calendars=[
            dict(name="Общий", count=4, dayCount=0, failed=True),
            dict(name="Дом", count=0, dayCount=0, rightsKnown=False, canCreate=True, canDelete=True)])
        self.status(WORK, cloud)
        self.el("#open-sync").click()
        panels = self.el(".sync-source")
        expect(panels).to_have_count(2)
        expect(panels.first).to_contain_text("Событий за день — 1 · всего — 18")
        expect(panels.first).to_contain_text("создание, изменение, удаление")
        expect(panels.first.locator(".plan-warning")).to_have_count(0)
        expect(panels.last).to_contain_text("Неполный ответ")
        expect(panels.last).to_contain_text("Число пропущенных событий неизвестно")
        expect(panels.last.locator("li").first).to_contain_text("Только чтение")
        expect(panels.last.locator("li").first).to_contain_text("Ошибка чтения")
        expect(panels.last.locator("li").last).to_contain_text("Нет событий в загруженном периоде")
        expect(panels.last.locator("li").last).to_contain_text("Сервер не сообщил права")
        self.assertFalse(self.sent("refresh"))
        self.el("[data-plan=refresh]").click()
        self.assertEqual([None], self.sent("refresh"))
        self.status(WORK, dict(WORK, group="iCloud", calendars=[]))
        self.receive("refreshDone", dict(ok=True))
        expect(panels.last.locator(".plan-warning")).to_have_count(0)
        expect(panels.last).to_contain_text("Нет доступных календарей")

    def test_paused_login_has_local_countdown_and_settings_recovery(self):
        self.status(dict(WORK, failed=True, authFailed=True, pausedUntilUtc="2026-12-21T06:03:03Z"))
        self.el("#open-sync").click()
        expect(self.el(".sync-pause")).to_contain_text("1:03")
        self.page.clock.fast_forward(5000)
        expect(self.el(".sync-pause")).to_contain_text("0:58")
        expect(self.el("[data-plan=refresh]")).to_have_count(0)
        self.el("[data-plan=accounts]").click()
        self.assertEqual([None], self.sent("openAccounts"))
        self.assertFalse(self.sent("refresh"))

    def test_selection_recomputes_freshness_without_polling(self):
        self.status(dict(group="Exchange", loading=True, current=dict(full=True, calendarIndex=1, calendarCount=2)))
        self.el("#open-sync").click()
        expect(self.el(".sync-source")).to_contain_text("Первая загрузка")
        expect(self.el(".sync-source")).to_contain_text("календарь 1 из 2")
        self.status(WORK)
        expect(self.el(".sync-freshness")).to_contain_text("только что")
        expect(self.el(".sync-range").first).to_contain_text("14.12 09:51")
        expect(self.el(".sync-times")).to_contain_text("10:03")
        self.el('#mini-grid [data-date="2026-12-28"]').click()
        expect(self.el(".sync-freshness")).to_contain_text("Загружаю день")
        self.status(dict(WORK, shownDate="2026-12-28", daySuccessUtc=FULL["successUtc"]))
        expect(self.el(".sync-freshness.delayed")).to_contain_text("10 мин назад")
        self.status(dict(WORK, shownDate="2026-12-28", daySuccessUtc=None, partialDay=True))
        expect(self.el(".sync-freshness")).to_contain_text("День загружен частично")
        self.assertFalse(self.sent("refresh"))

    def test_confirmed_write_waits_for_a_read_that_started_after_save(self):
        self.status(WORK)
        self.el("#new-event").click()
        self.el("#new-subject").fill("Сохранено")
        self.el("#new-save").click()
        operation, = self.sent("createEvent")
        self.receive("createResult", dict(operationId=operation["operationId"], ok=True, awaitingSync=True,
                                          pendingGroups=["Exchange"], pendingSinceUtc=NOW, pendingFull=True))
        self.el("#open-sync").click()
        wait = self.el(".sync-controls .plan-warning")
        expect(wait).to_contain_text("Изменение сохранено")
        self.status(dict(WORK, fullSuccessUtc="2026-12-21T06:02:05Z"))
        expect(wait).to_be_visible()
        self.status(dict(WORK, fullSuccessUtc="2026-12-21T06:02:07Z",
                         fullSuccessStartedUtc="2026-12-21T06:02:01Z"))
        expect(wait).to_have_count(0)
        self.assertFalse(self.sent("refresh"))

    def test_maximum_and_protected_info_do_not_reveal_calendar_details(self):
        self.receive("privacy", dict(mode="personal"))
        self.status(WORK, dict(WORK, group="iCloud", calendars=[dict(name="PRIVATE", number=2)]))
        self.el("#open-sync").click()
        expect(self.el("#day-overview")).to_contain_text("Календарь 2")
        expect(self.el("#day-overview")).not_to_contain_text("PRIVATE")
        self.receive("privacy", dict(mode="maximum"))
        self.state(day.MEETING)
        self.status(dict(WORK, group="Календари", failed=True, authFailed=True))
        self.el("#open-sync").click()
        panel = self.el("#day-overview")
        expect(panel).not_to_contain_text("Exchange")
        expect(panel).not_to_contain_text("iCloud")
        expect(panel).not_to_contain_text("Работа")
        expect(panel.locator("[data-plan=accounts]")).to_have_count(0)
        expect(panel).to_contain_text("выключи защиту экрана")
        self.assertFalse(self.sent("refresh"))

    def test_compact_dark_layout_is_scrollable_without_horizontal_overflow(self):
        self.page.set_viewport_size(dict(width=983, height=510))
        self.receive("theme", dict(dark=True))
        self.receive("settings", dict(sidebarCollapsed=False))
        self.status(dict(WORK, calendars=[dict(name="ОченьДлинноеИмя" * 25, count=4, dayCount=1)]))
        self.el("#toggle-sidebar").click()
        self.el("#open-sync").click()
        expect(self.el(".sidebar")).to_be_hidden()
        expect(self.el(".sync-source")).to_be_visible()
        self.el(".sync-calendars li").scroll_into_view_if_needed()
        self.assertTrue(self.el("#panel-scroll").evaluate("el => el.scrollWidth <= el.clientWidth"))
        self.assertFalse(self.sent("refresh"))


if __name__ == "__main__":
    unittest.main()
