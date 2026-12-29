"""Выбор календарей для уведомлений. Браузер без сети, мост и календари тестовые."""
import unittest

from playwright.sync_api import expect

if __package__:
    from . import test_day as day
else:
    import test_day as day


WORK = dict(day.CALENDAR, name="Работа")
HIDDEN = dict(day.HOME, name="Личные планы")
OTHER = dict(WORK, id="exchange:other", name="Встречи команды")


class NotificationSettingsTests(unittest.TestCase):
    setUpClass = classmethod(day.DayTests.setUpClass.__func__)
    setUp = day.DayTests.setUp
    tearDown = day.DayTests.tearDown
    state = day.DayTests.state
    receive = day.DayTests.receive
    sent = day.DayTests.sent

    def calendars(self, *rows):
        self.receive("state", dict(calendars=rows, events=[]))

    def open_settings(self):
        self.receive("accounts", {})
        self.el(".settings-nav [data-section=notifications]").click()

    def checkbox(self, calendar):
        return self.el('#notification-calendars input[value="' + calendar["id"] + '"]')

    def test_hidden_and_readonly_calendars_have_independent_settings(self):
        self.receive("settings", dict(hidden=[HIDDEN["id"]], monitorCalendarIds=[WORK["id"]],
                                      filterMonitorCalendars=True))
        self.calendars(WORK, HIDDEN)
        self.open_settings()
        expect(self.el("#notification-mode option")).to_have_text(
            ["Карточки WinCal", "Стандартные уведомления Windows", "Не показывать"])
        expect(self.el("#notification-calendars small")).to_have_text(["Exchange", "iCloud · скрыт"])
        expect(self.checkbox(HIDDEN)).to_be_checked()
        expect(self.checkbox(WORK)).to_be_checked()
        self.assertFalse(self.sent("saveSettings"))
        self.checkbox(HIDDEN).uncheck()
        settings, = self.sent("saveSettings")
        self.assertEqual(settings["mutedCalendarIds"], [HIDDEN["id"]])
        self.assertEqual(settings["hidden"], [HIDDEN["id"]])
        self.assertEqual(settings["monitorCalendarIds"], [WORK["id"]])
        self.assertTrue(settings["filterMonitorCalendars"])
        self.el("#acc-cancel").click()
        self.open_settings()
        expect(self.checkbox(HIDDEN)).not_to_be_checked()
        self.assertFalse(self.sent("saveAccounts"))
        self.assertFalse(self.sent("testAccounts"))

    def test_all_modes_preserve_calendar_selection_and_card_options(self):
        self.receive("settings", dict(mutedCalendarIds=[WORK["id"]]))
        self.calendars(WORK, HIDDEN)
        self.open_settings()
        mode = self.el("#notification-mode")
        self.el("#notification-sound").uncheck()
        self.el("#notification-seconds").select_option("60")
        mode.select_option("windows")
        expect(self.el("#notification-calendars")).to_be_visible()
        expect(self.el("#notification-system")).to_be_visible()
        expect(self.el("#notification-options")).to_be_hidden()
        expect(self.checkbox(WORK)).not_to_be_checked()
        self.checkbox(HIDDEN).uncheck()
        mode.select_option("off")
        for part in ("calendar-settings", "calendars", "system", "options", "preview"):
            expect(self.el("#notification-" + part)).to_be_hidden()
        self.el("#notification-preview").evaluate("el => el.click()")
        self.assertFalse(self.sent("previewNotification"))
        self.assertEqual(self.sent("saveSettings")[-1]["notificationMode"], "off")
        self.el("#acc-cancel").click()
        self.calendars(WORK, OTHER, HIDDEN)
        self.open_settings()
        expect(mode).to_have_value("off")
        expect(self.el("#notification-calendars")).to_be_empty()
        mode.select_option("wincal")
        expect(self.checkbox(WORK)).not_to_be_checked()
        expect(self.checkbox(HIDDEN)).not_to_be_checked()
        expect(self.checkbox(OTHER)).to_be_checked()
        expect(self.el("#notification-seconds")).to_have_value("60")
        expect(self.el("#notification-sound")).not_to_be_checked()
        expect(self.el("#notification-system")).to_be_hidden()
        expect(self.el("#notification-options")).to_be_visible()
        self.el("#notification-preview").click()
        self.assertEqual(len(self.sent("previewNotification")), 1)
        self.assertEqual(self.sent("saveSettings")[-1]["mutedCalendarIds"], [WORK["id"], HIDDEN["id"]])

    def test_delayed_calendars_reordering_focus_and_offline_ids(self):
        self.receive("settings", dict(notificationMode="windows", mutedCalendarIds=["absent", WORK["id"]]))
        self.calendars()
        self.open_settings()
        expect(self.el("#notification-calendars")).to_contain_text("Пока нет загруженных календарей")
        self.calendars(HIDDEN)
        self.checkbox(HIDDEN).press("Space")
        self.assertEqual(self.sent("saveSettings")[-1]["mutedCalendarIds"], ["absent", WORK["id"], HIDDEN["id"]])
        self.calendars(WORK, OTHER, HIDDEN)
        expect(self.checkbox(HIDDEN)).to_be_focused()
        expect(self.checkbox(WORK)).not_to_be_checked()
        expect(self.checkbox(OTHER)).to_be_checked()
        self.checkbox(WORK).check()
        self.assertEqual(self.sent("saveSettings")[-1]["mutedCalendarIds"], ["absent", HIDDEN["id"]])
        self.calendars(OTHER, dict(HIDDEN, name="Семья <b>тест</b>"))
        expect(self.el("#notification-calendars b")).to_have_count(0)
        expect(self.el("#notification-calendars")).to_contain_text("Семья <b>тест</b>")
        self.assertEqual(len(self.sent("saveSettings")), 2)

    def test_privacy_and_reset_empty_calendar_names_before_reopening(self):
        self.calendars(WORK, HIDDEN)
        self.open_settings()
        self.checkbox(HIDDEN).uncheck()
        self.receive("privacy", dict(mode="personal"))
        expect(self.el("#notification-calendars")).to_be_empty()
        self.calendars(WORK, HIDDEN)
        expect(self.el("#notification-calendars")).to_be_empty()
        self.receive("privacy", dict(mode="normal"))
        self.calendars(WORK, HIDDEN)
        expect(self.checkbox(HIDDEN)).not_to_be_checked()
        self.receive("resetSession", {})
        expect(self.el("#notification-calendars")).to_be_empty()
        self.assertEqual(len(self.sent("saveSettings")), 1)

    def test_long_calendar_list_in_both_themes_and_compact_window(self):
        self.calendars(*[dict(WORK, id="cal-" + str(i), name="Очень длинное название " * 3)
                         for i in range(18)])
        self.open_settings()
        for dark in (True, False):
            self.receive("theme", dict(dark=dark))
            for w, h in ((983, 510), (1440, 960)):
                self.page.set_viewport_size(dict(width=w, height=h))
                for selector in ("#notification-calendars", ".dialog.settings"):
                    self.assertTrue(self.el(selector).evaluate("el => el.scrollWidth <= el.clientWidth"))
                last = self.el("#notification-calendars input").last
                last.scroll_into_view_if_needed()
                expect(last).to_be_in_viewport()
                self.el("#notification-preview").scroll_into_view_if_needed()
                expect(self.el("#notification-preview")).to_be_in_viewport()
                self.el("#acc-cancel").scroll_into_view_if_needed()
                expect(self.el("#acc-cancel")).to_be_in_viewport()
        self.assertFalse(self.sent("saveSettings"))

    def test_fixed_screen_survives_hotplug_without_fallback_or_changing_settings(self):
        a = dict(id="screen:a", name="Экран 1 · Встроенный · 1920 × 1080")
        b = dict(id="screen:b", name="Экран 2 · Внешний · 2560 × 1440")
        self.receive("notificationScreens", dict(screens=[a, b]))
        self.open_settings()
        monitor = self.el("#notification-monitor")
        expect(self.el("#notification-monitor option")).to_have_text(
            ["С активным окном", "С курсором мыши", a["name"], b["name"]])
        monitor.select_option(a["id"])
        self.assertEqual(self.sent("saveSettings")[-1]["notificationMonitor"], a["id"])
        self.receive("notificationScreens", dict(screens=[b]))
        expect(monitor).to_have_value(a["id"])
        expect(self.el("#notification-monitor option:checked")).to_have_text("Выбранный экран отключён")
        expect(self.el("#notification-monitor-note")).to_be_visible()
        expect(self.el("#notification-preview")).to_be_disabled()
        self.assertEqual(len(self.sent("saveSettings")), 1)
        self.el("#notification-sound").uncheck()
        self.assertEqual(self.sent("saveSettings")[-1]["notificationMonitor"], a["id"])
        self.el("#acc-cancel").click()
        self.open_settings()
        expect(self.el("#notification-preview")).to_be_disabled()
        self.receive("notificationScreens", dict(screens=[b, a]))
        expect(monitor).to_have_value(a["id"])
        expect(self.el("#notification-monitor option:checked")).to_have_text(a["name"])
        expect(self.el("#notification-preview")).to_be_enabled()
        expect(self.el("#notification-monitor-note")).to_be_hidden()
        self.receive("notificationScreens", dict(screens=[]))
        monitor.select_option("pointer")
        expect(self.el("#notification-preview")).to_be_enabled()
        self.assertEqual(self.sent("saveSettings")[-1]["notificationMonitor"], "pointer")


if __name__ == "__main__":
    unittest.main()
