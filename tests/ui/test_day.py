"""Проверка интерфейса WinCal без сети, профиля Windows и реальных календарей."""
import datetime as dt
from pathlib import Path
import unittest

from playwright.sync_api import expect, sync_playwright


PAGE = Path(__file__).resolve().parents[2] / "src/WinCal/wwwroot/index.html"
CALENDAR = dict(id="exchange:test", group="Exchange", name="Тест", color="#248be7")
HOME = dict(id="icloud:home", group="iCloud", name="Дом", color="#df6123", canCreate=False)
MEETING = dict(id="a", calendarId=CALENDAR["id"], subject="Совещание",
               startLocal="2026-12-21T10:00:00", endLocal="2026-12-21T11:00:00",
               revision="first", canDelete=True,
               joinUrl="https://example.com/old", response="noreply", canRespond=True)


class DayTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        pw = sync_playwright().start()
        cls.addClassCleanup(pw.stop)
        cls.browser = pw.chromium.launch(headless=True)
        cls.addClassCleanup(cls.browser.close)

    def setUp(self):
        page = self.browser.new_page(offline=True, locale="ru-RU", timezone_id="Etc/GMT-4")
        self.addCleanup(page.close)
        self.page = page
        self.el = page.locator
        page.set_default_timeout(3000)
        self.errors = []
        page.on("pageerror", lambda error: self.errors.append(str(error)))
        now = dt.datetime.fromisoformat("2026-12-21T10:02:00+04:00")
        page.clock.install(time=now - dt.timedelta(minutes=1))
        page.clock.pause_at(now)
        page.add_init_script("""
            window.sent = [];
            window.chrome = window.chrome || {};
            window.chrome.webview = {
                postMessage(m) { window.sent.push(m) },
                addEventListener(type, cb) {
                    window.receive = (type, payload) => cb({data: {type, payload}})
                }
            };
        """)
        page.goto(PAGE.as_uri())
        self.state(MEETING)

    def tearDown(self):
        self.assertEqual([], self.errors)

    def receive(self, kind, payload):
        self.page.evaluate("([type, data]) => receive(type, data)", [kind, payload])

    def state(self, *events):
        self.receive("state", dict(events=events, calendars=[CALENDAR]))

    def sent(self, kind):
        return self.page.evaluate("t => sent.filter(m => m.type === t).map(m => m.payload)", kind)

    def next_day(self):
        self.el("#grid-next").click()

    def new_event(self):
        self.el("#new-event").click()
        self.el("#new-subject").fill("Черновик")

    def invitation_details(self, event=MEETING, **fields):
        request = self.sent("requestInvitation")[-1]
        date = dict(startLocal=event["startLocal"], endLocal=event["endLocal"], conflictCount=0,
                    conflictMinutes=0, fullConflict=False, workConflicts=0, personalConflicts=0, incomplete=False)
        data = dict(**date, **request, ok=True, subject=event["subject"], organizer="Организатор",
                    organizerEmail="host@example.org", canNotify=True, recurring=event.get("recurring", False),
                    allDay=False, count=1, conflictedDates=0, dates=[date], alternatives=[],
                    alternativeReason="Нет вариантов", freshUntilUtc="2026-12-21T06:05:00Z")
        if request.get("response"):
            data.update(previewToken="confirmed", expiresUtc="2026-12-21T06:07:00Z")
        self.receive("invitationDetails", {**data, **fields})

    def transfer_preview(self, **fields):
        request = self.sent("previewTransfer")[-1]
        data = dict(requestId=request["requestId"], ok=True, token="preview",
                    expiresUtc="2026-12-21T06:07:00Z", recurring=request["wholeSeries"],
                    subject=request.get("subject", MEETING["subject"]),
                    startLocal=request.get("startLocal", MEETING["startLocal"]),
                    endLocal=request.get("endLocal", MEETING["endLocal"]),
                    dates=[], excluded=[], changed=[], warnings=[], sourceZone="UTC", targetZone="UTC",
                    sourceReminders=[15], targetReminders=[15], requiresDisclosure=False,
                    private=False, free=False, hasBody=False, hasLocation=False, canMove=True, canCopy=True)
        self.receive("transferPreview", {**data, **fields})

    def test_compact_first_launch_keeps_calendar_and_settings_accessible(self):
        self.page.set_viewport_size(dict(width=983, height=510))
        self.receive("settings", dict(sidebarCollapsed=False))
        expect(self.el(".sidebar")).to_be_hidden()
        self.el("#toggle-sidebar").click()
        expect(self.el(".sidebar")).to_be_visible()
        self.page.keyboard.press("Escape")
        expect(self.el(".sidebar")).to_be_hidden()
        self.el("#open-settings").click()
        self.receive("accounts", {})
        self.el("#acc-save").scroll_into_view_if_needed()
        expect(self.el("#acc-save")).to_be_in_viewport()
        self.el("#acc-cancel").click()
        self.page.set_viewport_size(dict(width=1440, height=1250))
        expect(self.el(".sidebar")).to_be_visible()
        self.assertFalse(self.sent("saveSettings"))

    def test_updates_are_downloaded_without_starting_installation(self):
        def status(state, **details):
            self.receive("updateStatus", dict(state=state, running="1.5.2", **details))

        status("idle")
        expect(self.el("#update-open")).to_be_hidden()
        self.receive("accounts", {})
        self.el(".settings-nav [data-section=updates]").press("Enter")
        expect(self.el("#update-auto")).to_be_checked()
        expect(self.el("#update-every")).to_have_value("day")
        self.el("#update-auto").uncheck()
        self.el("#update-every").select_option("week")
        saved = self.sent("saveSettings")[-1]
        self.assertFalse(saved["updateAuto"])
        self.assertEqual("week", saved["updateEvery"])
        self.el("#update-check").click()
        self.assertEqual([None], self.sent("checkUpdate"))
        status("downloading", version="1.6.0", percent=63)
        expect(self.el("#update-progress")).to_have_js_property("value", 63)
        expect(self.el("#update-install")).to_be_hidden()
        self.el("#acc-cancel").click()
        status("ready", version="1.6.0")
        self.el("#update-open").click()
        self.receive("accounts", {})
        expect(self.el("#update-status")).to_contain_text("1.6.0")
        self.assertFalse(self.sent("installUpdate"))
        self.el("#update-install").click()
        self.assertEqual([None], self.sent("installUpdate"))
        status("offline")
        expect(self.el("#update-check")).to_be_enabled()
        status("disabled")
        expect(self.el("#update-check")).to_be_disabled()

    def test_calendar_order_changes_columns_and_survives_reload(self):
        home = dict(MEETING, id="b", calendarId=HOME["id"], startLocal="2026-12-21T10:30")
        snapshot = dict(calendars=[CALENDAR, HOME], events=[MEETING, home])
        self.receive("state", snapshot)
        work_box = self.el('#events [data-id="a"]')
        home_box = self.el('#events [data-id="b"]')
        self.assertLess(work_box.bounding_box()["x"], home_box.bounding_box()["x"])

        self.receive("accounts", {})
        self.el(".settings-nav [data-section=order]").press("Enter")
        mode = self.el("#calendar-order-mode")
        self.assertEqual("time", mode.input_value())
        mode.select_option("calendar")
        rows = self.el("#calendar-order li")
        self.assertTrue(rows.first.locator("[data-step='-1']").is_disabled())
        rows.last.locator("[data-step='-1']").press("Space")
        self.assertIn("Дом", rows.first.inner_text())
        self.assertTrue(rows.first.locator("button:focus").count())
        self.assertLess(home_box.bounding_box()["x"], work_box.bounding_box()["x"])
        mode.select_option("time")
        self.assertLess(work_box.bounding_box()["x"], home_box.bounding_box()["x"])
        mode.select_option("calendar")
        self.el("#acc-cancel").click()
        self.assertFalse(self.sent("saveAccounts"))
        self.el("[data-view=monitor]").click()
        saved = self.sent("saveSettings")[-1]
        self.assertEqual([HOME["id"], CALENDAR["id"]], saved["calendarOrder"])
        self.page.reload()
        self.receive("settings", saved)
        self.receive("state", snapshot)
        self.assertTrue(self.el("#monitor-strip").is_visible())
        self.assertLess(home_box.bounding_box()["x"], work_box.bounding_box()["x"])
        self.assertFalse(self.sent("saveSettings"))

    def test_calendar_columns_handle_chains_same_calendar_and_touching_edges(self):
        extra = dict(HOME, id="icloud:extra", name="Спорт")

        def block(key, cal, start, end):
            return dict(MEETING, id=key, calendarId=cal["id"],
                        startLocal="2026-12-21T" + start, endLocal="2026-12-21T" + end)

        events = [block("a", CALENDAR, "09:00", "12:00"),
                  block("b", HOME, "10:00", "11:00"), block("c", HOME, "10:00", "10:30"),
                  block("d", extra, "10:30", "11:00"), block("e", HOME, "12:00", "13:00")]
        self.receive("state", dict(calendars=[CALENDAR, HOME, extra], events=events))
        self.receive("settings", dict(orderByCalendar=True, calendarOrder=[HOME["id"], extra["id"], CALENDAR["id"]]))

        def left(key):
            return self.el(f'#events [data-id="{key}"]').bounding_box()["x"]

        self.assertLess(left("b"), left("c"))
        self.assertEqual(left("c"), left("d"))
        self.assertLess(left("d"), left("a"))
        self.assertEqual(left("b"), left("e"))
        self.assertGreater(self.el('#events [data-id="e"]').bounding_box()["width"],
                           2 * self.el('#events [data-id="a"]').bounding_box()["width"])

    def test_calendar_order_preserves_absent_sources_and_appends_new_calendars(self):
        self.receive("settings", dict(orderByCalendar=True, hidden=[CALENDAR["id"]],
                                      calendarOrder=[CALENDAR["id"], HOME["id"]]))
        self.receive("accounts", {})
        self.el(".settings-nav [data-section=order]").click()
        extra = dict(HOME, id="icloud:extra", name="Спорт")
        self.receive("state", dict(calendars=[extra, CALENDAR], events=[]))
        rows = self.el("#calendar-order li")
        self.assertIn("скрыт", rows.first.inner_text())
        rows.first.locator("[data-step='1']").click()
        saved = self.sent("saveSettings")[-1]
        self.assertEqual([extra["id"], HOME["id"], CALENDAR["id"]], saved["calendarOrder"])
        self.assertEqual([CALENDAR["id"]], saved["hidden"])
        self.receive("state", dict(calendars=[CALENDAR, HOME, extra], events=[]))
        self.assertIn("Дом", rows.nth(1).inner_text())

    def test_start_time_precedes_title_even_on_compact_overlaps(self):
        short = dict(MEETING, id="b", calendarId=HOME["id"], subject="Звонок",
                     startLocal="2026-12-21T10:20", endLocal="2026-12-21T10:35", recurring=True)
        self.receive("state", dict(calendars=[CALENDAR, HOME], events=[MEETING, short]))
        for mode, first in [("day", "10:00"), ("monitor", "10:00–11:00")]:
            self.el(f"[data-view={mode}]").click()
            boxes = self.el("#events .ev")
            self.assertEqual([first, "10:20"], boxes.locator(".ev-start").all_inner_texts())
            self.assertEqual("до 11:00", boxes.first.locator(".ev-end").text_content())
            self.assertNotIn("10:35", boxes.last.inner_text())
            for box in boxes.all():
                start = box.locator(".ev-start").bounding_box()
                title = box.locator(".ev-title").bounding_box()
                rect = box.bounding_box()
                # В «Дне» и в коротких карточках время слева, на втором мониторе — строкой выше.
                self.assertTrue(start["x"] + start["width"] <= title["x"] or
                                (mode == "monitor" and start["y"] + start["height"] <= title["y"] + 1))
                self.assertGreaterEqual(start["y"], rect["y"] - 1)
                self.assertLessEqual(start["y"] + start["height"], rect["y"] + rect["height"] + 1)
        boxes.last.locator(".ev-start").click()
        self.assertTrue(boxes.last.evaluate("e => e.classList.contains('selected')"))

    def test_short_monitor_labels_leave_space_above_and_below(self):
        self.page.set_viewport_size(dict(width=1430, height=1253))
        # При подгонке под единственную встречу карточка уже не короткая.
        self.receive("settings", dict(secondMonitor=True, expandMonitorHours=True))
        self.el("#day-next").click()
        self.state(dict(MEETING, recurring=True, startLocal="2026-12-22T08:45", endLocal="2026-12-22T09:25"))
        card = self.el("#events .ev")
        box = card.bounding_box()
        hour = self.el(".hour-row").first.bounding_box()["height"]
        self.assertAlmostEqual(hour * 40 / 60, box["height"], delta=0.1)
        self.assertEqual("08:45", card.locator(".ev-start").inner_text())
        for selector in [".ev-start", ".ev-title", ".ev-repeat svg"]:
            label = card.locator(selector).bounding_box()
            top = label["y"] - box["y"]
            bottom = box["height"] - label["height"] - top
            self.assertGreaterEqual(min(top, bottom), 3.9, selector)
            self.assertAlmostEqual(top, bottom, delta=0.5)

    def test_monitor_keeps_end_time_when_location_would_be_cut_off(self):
        self.page.set_viewport_size(dict(width=1430, height=1253))
        self.receive("settings", dict(secondMonitor=True, hideMonitorNight=True, monitorDayEnd=23))
        event = dict(MEETING, subject="Вечер в театре", location="Театральная площадь",
                     startLocal="2026-12-21T10:30", endLocal="2026-12-21T11:30")
        self.state(event, dict(event, id="b"), dict(event, id="c"))
        card = self.el('#events [data-id="a"]')
        card.click()
        self.assertAlmostEqual(67, card.bounding_box()["height"], delta=1)
        self.assertEqual("10:30–11:30", card.locator(".ev-start").inner_text())
        expect(card.locator(".ev-title")).to_be_in_viewport(ratio=1)
        expect(card.locator(".ev-sub:not(.ev-end)")).to_be_hidden()
        self.assertIn(event["location"], self.el("#insp-body").inner_text())

        self.page.set_viewport_size(dict(width=1430, height=1600))
        expect(card.locator(".ev-sub:not(.ev-end)")).to_be_in_viewport(ratio=1)

    def test_monitor_rechecks_details_after_scrolling_past_day_boundary(self):
        self.page.set_viewport_size(dict(width=1430, height=1253))
        self.receive("settings", dict(secondMonitor=True, hideMonitorNight=True, monitorDayEnd=23))
        self.state(dict(MEETING, location="Большой зал",
                        startLocal="2026-12-21T08:30", endLocal="2026-12-21T09:30"))
        card = self.el("#events .ev")
        expect(card.locator(".ev-title")).to_be_in_viewport(ratio=1)
        self.assertEqual("08:30–09:30", card.locator(".ev-start").inner_text())
        location = card.locator(".ev-sub:not(.ev-end)")
        expect(location).to_be_hidden()
        self.el("#scroller").evaluate("el => el.scrollTop -= 90")
        self.assertEqual(location.evaluate("""el => el.getBoundingClientRect().bottom <=
            el.closest('.ev').getBoundingClientRect().bottom"""), True)

    def test_day_rechecks_wrapped_location_on_zoom(self):
        self.page.set_viewport_size(dict(width=1430, height=1253))
        event = dict(MEETING, location="Театральная площадь, главный вход, второй этаж")
        self.state(event, dict(event, id="b"), dict(event, id="c"))
        card = self.el('#events [data-id="a"]')
        location = card.locator(".ev-sub:not(.ev-end)")
        expect(location).to_be_hidden()
        expect(card.locator(".ev-end")).to_be_in_viewport(ratio=1)
        self.el("#zoom-in").press("Enter")
        expect(location).to_be_in_viewport(ratio=1)
        self.assertGreater(location.bounding_box()["height"], card.locator(".ev-end").bounding_box()["height"])
        self.el("#zoom-out").press("Enter")
        expect(location).to_be_hidden()

    def test_tomorrow_four_columns_give_titles_priority_then_restore_time(self):
        self.page.set_viewport_size(dict(width=1430, height=1253))
        self.receive("settings", dict(secondMonitor=True))
        self.el("#day-next").click()

        def meeting(key, subject, start, end):
            return dict(MEETING, id=key, subject=subject, recurring=True,
                        startLocal="2026-12-22T" + start, endLocal="2026-12-22T" + end)

        long_title = "Обсуждение новых предложений " * 3
        events = [meeting("a", "Статус большого проекта", "12:30", "13:30"),
                  meeting("b", "О планах на следующий месяц", "12:30", "13:30"),
                  meeting("c", "Обсуждение новой программы", "12:30", "13:15"),
                  meeting("d", "План на следующую неделю", "12:30", "13:00"),
                  meeting("e", long_title, "13:00", "13:30")]
        self.state(*events)
        # Переразметка по ResizeObserver следует за реальным кадром браузера,
        # даже когда часы приложения в тесте остановлены.
        crowded = self.el('#events [data-id="e"]')
        start = crowded.locator(".ev-start")
        expect(start).to_be_hidden()
        for event in events[:4]:
            card = self.el(f'#events [data-id="{event["id"]}"]')
            self.assertAlmostEqual(230, card.bounding_box()["width"], delta=1)
            self.assertEqual(event["subject"], card.locator(".ev-title").text_content())
            self.assertTrue(card.evaluate("""el => {
                const text = el.querySelector('.ev-content');
                const title = el.querySelector('.ev-title');
                return title.scrollWidth <= title.clientWidth + 1 &&
                    text.scrollHeight <= text.clientHeight + 3 && text.scrollWidth <= text.clientWidth + 1 &&
                    text.offsetTop >= 0 && text.offsetTop + text.offsetHeight <= el.clientHeight + 1;
            }"""), event["subject"])
        self.assertTrue(self.el('#events [data-id="a"] .ev-start').is_visible())
        self.assertIn(long_title, crowded.get_attribute("title"))
        self.assertIn("13:00 — 13:30", crowded.get_attribute("title"))

        # После расширения тот же блок снова показывает время без нового снимка.
        self.page.set_viewport_size(dict(width=4000, height=1253))
        expect(start).to_be_visible()
        self.page.set_viewport_size(dict(width=1430, height=1253))
        expect(start).to_be_hidden()

    def test_hour_lines_continue_behind_labels_after_zoom_and_view_change(self):
        # Первая линия попадает на заголовок при всех трёх масштабах.
        self.page.set_viewport_size(dict(width=1430, height=1253))

        def visible_at(line, x, behind=None):
            # Chromium учитывает видимую область и порядок слоёв под указателем.
            return line.evaluate("""(line, [x, behind]) => {
                line.style.pointerEvents = 'auto';
                const y = line.getBoundingClientRect().y + 0.5;
                const stack = document.elementsFromPoint(x, y);
                line.style.removeProperty('pointer-events');
                const label = behind ? stack.find(el => el.matches(behind)) : null;
                return stack.includes(line) && (!behind || (label && stack.indexOf(label) < stack.indexOf(line)));
            }""", [x, behind])

        for mode, zoom in [(False, 1), (False, 1.37), (True, 1)]:
            # Для проверки пересечения с подписью нужен известный масштаб.
            self.receive("settings", dict(zoom=zoom, secondMonitor=mode, expandMonitorHours=True))
            # В режиме монитора название второй строкой, поэтому начало раньше.
            self.state(dict(MEETING, startLocal="2026-12-21T09:" + ("15" if mode else "49"),
                            endLocal="2026-12-21T13:00"))
            self.page.clock.run_for(100)
            lines = self.el("#events .ev-hour")
            self.assertEqual(3, lines.count())
            for i, line in enumerate(lines.all()):
                grid = self.el(".hour-line").nth(10 + i).bounding_box()
                self.assertAlmostEqual(grid["y"], line.bounding_box()["y"], delta=0.5)
                self.assertEqual("none", line.evaluate("e => getComputedStyle(e).pointerEvents"))
                self.assertTrue(visible_at(line, grid["x"] + grid["width"] - 40))
            title = self.el("#events .ev-title").bounding_box()
            self.assertLessEqual(title["y"], lines.first.bounding_box()["y"])
            self.assertLess(lines.first.bounding_box()["y"], title["y"] + title["height"])
            self.assertTrue(visible_at(lines.first, title["x"] + 5, ".ev-title"))
            self.assertTrue(visible_at(lines.last, title["x"] + 5))
            # Под подписью и на свободной части выбранной карточки линия полупрозрачна.
            self.el("#events .ev").click()
            title = self.el("#events .selected .ev-title").bounding_box()
            now = self.el("#events .ev-now")
            self.assertAlmostEqual(self.el("#nowline").bounding_box()["y"], now.bounding_box()["y"], delta=0.5)
            self.assertTrue(visible_at(now, title["x"] + 5, ".ev-content"))
            self.assertTrue(visible_at(now, title["x"] + title["width"] + 60))
            self.assertTrue(0 < now.evaluate("e => Number(getComputedStyle(e).opacity)") < 1)
            expect(self.el("#nowline")).to_have_css("opacity", "1")

    def test_drag_time_replaces_original_until_cancel(self):
        self.state(dict(MEETING, canEdit=True))
        block = self.el("#events .ev")
        box = block.bounding_box()
        x, y = box["x"] + 35, box["y"] + 10
        self.page.mouse.move(x, y)
        self.page.mouse.down()
        self.page.mouse.move(x, y + box["height"] / 2)
        self.assertIn("10:30 — 11:30", block.inner_text())
        self.assertNotIn("10:00", block.inner_text())
        self.assertNotIn("до 11:00", block.inner_text())
        self.page.keyboard.press("Escape")
        self.page.mouse.up()
        self.assertIn("10:00", block.inner_text())
        self.assertIn("до 11:00", block.inner_text())
        self.assertFalse(self.sent("updateEvent"))

    def test_monitor_restores_day_preferences_and_keeps_month_visible(self):
        prefs = dict(sidebarCollapsed=True, inspectorPinned=False, zoom=1.25)
        self.receive("settings", prefs)
        self.assertFalse(self.el("#monitor-strip").is_visible())
        self.el("[data-view=monitor]").press("Enter")
        saved = self.sent("saveSettings")[-1]
        self.assertTrue(saved["secondMonitor"])
        self.assertTrue(all(saved[k] == v for k, v in prefs.items()))
        self.el("#toggle-sidebar").click()
        self.assertTrue(self.el("#cal-groups").is_visible())
        self.page.keyboard.press("Escape")
        self.assertFalse(self.el("#cal-groups").is_visible())
        self.el("#monitor-current").click()
        self.assertIn("Совещание", self.el("#insp-body").inner_text())
        for w, h in [(1430, 1253), (1100, 600)]:
            self.page.set_viewport_size(dict(width=w, height=h))
            self.page.clock.run_for(100)
            month = self.el(".mini").bounding_box()
            strip = self.el("#monitor-strip").bounding_box()
            self.assertEqual(42, self.el("#mini-grid [data-date]:visible").count())
            self.assertGreater(month["x"], w / 2)
            self.assertAlmostEqual(52, month["y"], delta=1)
            panel = self.el("#panel-scroll").bounding_box()
            self.assertGreaterEqual(panel["y"], month["y"] + month["height"] - 1)
            self.assertAlmostEqual(strip["y"] + strip["height"], h, delta=1)
            self.assertEqual(w, strip["width"])
            self.assertGreater(self.el("#panel-scroll").bounding_box()["height"], 60)
        self.el("[data-plan=back]").click()
        self.el("[data-view=day]").click()
        self.assertFalse(self.sent("saveSettings")[-1]["secondMonitor"])
        self.assertTrue(self.el(".window.collapsed.no-inspector .sidebar .mini").count())
        self.assertAlmostEqual(64.75 * prefs["zoom"], self.page.evaluate("HOUR"))
        self.page.reload()
        self.receive("settings", saved)
        self.state(MEETING)
        self.assertTrue(self.el("#monitor-strip").is_visible())
        self.assertTrue(self.el(".inspector .mini").is_visible())
        self.assertFalse(self.sent("saveSettings"))

    def test_monitor_gradient_follows_theme_and_phase(self):
        self.el("[data-view=monitor]").click()
        strip = self.el("#monitor-strip")
        for dark in (False, True):
            self.receive("theme", dict(dark=dark))
            gradients = set()
            for start in ("10:30", "10:10"):
                self.state(dict(MEETING, startLocal="2026-12-21T" + start))
                gradient = strip.evaluate("el => getComputedStyle(el).backgroundImage")
                self.assertTrue(gradient.startswith("linear-gradient("), gradient)
                self.assertIn("rgb(32, 49, 71)" if dark else "rgb(225, 238, 255)", gradient)
                gradients.add(gradient)
            self.assertEqual(2, len(gradients))

    def test_monitor_live_clock_and_next_day(self):
        self.el("[data-view=monitor]").click()
        first = dict(MEETING, startLocal="2026-12-21T10:13", endLocal="2026-12-21T10:43")
        second = dict(MEETING, id="b", subject="Завтрак", startLocal="2026-12-22T08:00", endLocal="2026-12-22T09:00")
        self.state(second, first, dict(MEETING, id="c", allDay=True), dict(MEETING, id="d", response="declined"))
        strip = self.el("#monitor-strip")
        self.assertEqual("normal", strip.get_attribute("data-phase"))
        self.assertIn("Через 11 мин", strip.inner_text())
        self.assertIn("Завтрак", self.el(".monitor-agenda").inner_text())
        self.page.clock.fast_forward(60_000)
        self.assertEqual("soon", strip.get_attribute("data-phase"))
        self.page.clock.fast_forward(10 * 60_000)
        self.assertEqual("normal", strip.get_attribute("data-phase"))
        current = self.el("#monitor-current")
        self.assertIn("Сейчас, до 10:43", current.inner_text())
        self.assertIn("Совещание", current.inner_text())
        self.assertIn("Завтрак", self.el("#monitor-event").inner_text())
        self.page.clock.fast_forward(15 * 60_000)
        self.assertAlmostEqual(0.5, self.el("#monitor-progress").evaluate(
            "el => el.firstElementChild.offsetWidth / el.offsetWidth"), delta=0.02)
        self.page.clock.fast_forward(15 * 60_000)
        self.assertFalse(self.el("#monitor-progress").is_visible())
        self.assertNotIn("Совещание", current.inner_text())
        self.assertEqual("Завтра", self.el("#monitor-countdown").inner_text())
        self.assertIn("Завтрак", strip.inner_text())
        self.page.clock.fast_forward(14 * 3600_000)
        self.assertIn("22 декабря", self.el("#day-title").inner_text())
        self.assertIn("Через 7 ч 17 мин", strip.inner_text())
        self.el("#toggle-sidebar").click()
        self.el(".cal-row").click()
        self.assertNotIn("Завтрак", strip.inner_text())
        self.assertTrue(self.el("#monitor-event").is_disabled())
        self.receive("syncStatus", dict(sources=[dict(group="iCloud")]))
        self.assertIn("Нет полных данных", strip.inner_text())
        self.assertNotIn("свободно", strip.inner_text())

    def test_monitor_warns_about_next_meeting_during_current_one(self):
        long = dict(MEETING, id="long", startLocal="2026-12-21T09:30", endLocal="2026-12-21T12:00")
        soon = dict(MEETING, id="b", subject="Разбор", startLocal="2026-12-21T10:20", endLocal="2026-12-21T10:50")
        touching = dict(MEETING, id="c", subject="Обед", startLocal="2026-12-21T12:00", endLocal="2026-12-21T13:00")
        self.receive("settings", dict(secondMonitor=True))
        self.state(touching, long, soon)
        strip = self.el("#monitor-strip")
        self.assertEqual("normal", strip.get_attribute("data-phase"))
        self.assertEqual("Разбор", self.el("#monitor-title").inner_text())
        self.page.clock.fast_forward(8 * 60_000)
        self.assertEqual("soon", strip.get_attribute("data-phase"))
        self.assertEqual("Через 10 мин", self.el("#monitor-countdown").inner_text())
        self.assertIn("Совещание", self.el("#monitor-current").inner_text())
        self.page.clock.fast_forward(20 * 60_000)
        self.assertIn("ещё 1", self.el("#monitor-current-label").inner_text())
        # Встречи встык: предупреждаем до конца текущей.
        self.page.clock.fast_forward(80 * 60_000)
        self.assertEqual("soon", strip.get_attribute("data-phase"))
        self.assertEqual("Обед", self.el("#monitor-title").inner_text())

    def test_monitor_time_decides_then_answer_then_calendar_order(self):
        def item(key, cal, start, subject, response="accepted"):
            return dict(MEETING, id=key, calendarId=cal["id"], subject=subject, response=response,
                        startLocal="2026-12-21T" + start, endLocal="2026-12-21T12:00", canEdit=True, canRespond=False)

        self.receive("settings", dict(secondMonitor=True, calendarOrder=[CALENDAR["id"], HOME["id"]]))
        self.receive("state", dict(calendars=[HOME, CALENDAR], events=[
            item("late", CALENDAR, "10:45", "Разбор"), item("ask", CALENDAR, "10:30", "Приглашение", "noreply"),
            item("home", HOME, "10:30", "Завтрак"), item("work", CALENDAR, "10:30", "Планёрка")]))
        self.assertEqual("Планёрка", self.el("#monitor-title").inner_text())
        self.assertEqual("Через 28 мин", self.el("#monitor-countdown").inner_text())
        self.assertEqual("10:30", self.el("#monitor-time").inner_text())
        self.assertEqual("Одновременно: Завтрак, Приглашение", self.el("#monitor-same").inner_text())
        rows = self.el(".monitor-agenda button")
        self.assertEqual(["Планёрка", "Завтрак", "Приглашение", "Разбор"], rows.locator("strong").all_inner_texts())
        # Общее время пишем один раз.
        self.assertEqual(["10:30", "", "", "10:45"], rows.locator("time").all_inner_texts())
        rows.nth(1).click()
        self.assertIn("Завтрак", self.el("#insp-body").inner_text())
        self.el("#monitor-event").click()
        self.assertIn("Планёрка", self.el("#insp-body").inner_text())
        self.el("#edit-open").click()
        self.assertTrue(self.el("#monitor-event").is_disabled())
        self.el("#edit-cancel").click()
        self.receive("settings", dict(calendarOrder=[HOME["id"], CALENDAR["id"]]))
        self.receive("state", dict(calendars=[HOME, CALENDAR], events=[
            item("home", HOME, "10:30", "Завтрак"), item("work", CALENDAR, "10:30", "Планёрка")]))
        self.assertEqual("Завтрак", self.el("#monitor-title").inner_text())

    def test_monitor_shows_missing_answer_on_strip(self):
        self.receive("settings", dict(secondMonitor=True))
        self.state(MEETING, dict(MEETING, id="b", response="tentative", startLocal="2026-12-21T11:00",
                                 endLocal="2026-12-21T12:00"))
        self.assertEqual("Сейчас, до 11:00 · нет ответа", self.el("#monitor-current-label").inner_text())
        self.assertEqual("Возможно", self.el("#monitor-same").inner_text())
        self.assertTrue(self.el(".monitor-agenda .live.noreply").count())

    def test_monitor_says_free_only_when_every_calendar_counts(self):
        later = dict(MEETING, startLocal="2026-12-21T12:00", endLocal="2026-12-21T13:00")
        title = self.el("#monitor-current-title")
        self.receive("settings", dict(secondMonitor=True))
        self.state(later)
        self.assertEqual("Свободно до 12:00", title.inner_text())
        self.state(later, dict(MEETING, id="day", allDay=True, endLocal="2026-12-22T00:00"))
        self.assertEqual("Нет встреч до 12:00", title.inner_text())
        self.receive("settings", dict(hidden=[HOME["id"]]))
        self.state(later)
        self.assertEqual("Нет встреч до 12:00", title.inner_text())
        self.receive("settings", dict(hidden=[]))
        self.state()
        self.assertEqual("Свободно", title.inner_text())
        self.assertEqual("Нет ближайших встреч", self.el("#monitor-title").inner_text())
        self.assertIn("На сегодня всё", self.el(".monitor-agenda").inner_text())

    def test_monitor_across_midnight_keeps_date_and_opens_tomorrow(self):
        night = dict(MEETING, subject="Обзор проекта", endLocal="2026-12-22T00:30")
        tomorrow = dict(MEETING, id="b", subject="Звонок", startLocal="2026-12-22T00:15",
                        endLocal="2026-12-22T01:00")
        self.receive("settings", dict(secondMonitor=True))
        self.state(night, tomorrow)
        self.assertIn("до 22 декабря, 00:30", self.el("#monitor-current-label").inner_text())
        self.assertEqual("Завтра", self.el("#monitor-countdown").inner_text())
        self.assertEqual("00:15", self.el("#monitor-time").inner_text())
        self.page.clock.fast_forward((13 * 60 + 50) * 60_000)
        self.assertEqual("Через 23 мин", self.el("#monitor-countdown").inner_text())
        self.el("#monitor-event").click()
        self.assertIn("22 декабря", self.el("#day-title").inner_text())
        self.assertIn("Звонок", self.el("#insp-body").inner_text())

    def test_monitor_strip_fits_long_titles_and_list_keeps_every_meeting(self):
        self.receive("settings", dict(secondMonitor=True))
        group = [dict(MEETING, id=str(i), subject="Обсуждение новых предложений " * (1 + i % 3),
                      startLocal="2026-12-21T10:15") for i in range(17)]
        self.state(MEETING, *group)
        strip = self.el("#monitor-strip")
        for w, h in [(1430, 1253), (1100, 600)]:
            self.page.set_viewport_size(dict(width=w, height=h))
            self.page.clock.run_for(100)
            self.assertTrue(strip.evaluate("el => el.scrollWidth <= el.clientWidth && el.scrollHeight <= el.clientHeight"))
        self.page.set_viewport_size(dict(width=1430, height=1253))
        self.state(dict(MEETING, subject="Обсуждение новых предложений по развитию проекта",
                        startLocal="2026-12-21T10:15"))
        expect(self.el("#monitor-event.long")).to_have_count(1)
        # Глифы могут выступать на пару пикселей, третьей строки быть не должно.
        self.assertTrue(self.el(".monitor-line").evaluate(
            "el => el.scrollHeight < el.clientHeight + parseFloat(getComputedStyle(el).lineHeight) / 2"))
        self.assertTrue(strip.evaluate("el => el.scrollHeight <= el.clientHeight"))
        self.state(MEETING, *group)
        rows = self.el(".monitor-agenda button")
        self.assertEqual(18, rows.count())
        rows.last.click()
        self.assertTrue(self.el("#events .selected").count())

    def test_monitor_card_takes_free_columns_only_on_second_monitor(self):
        def block(key, start, end):
            return dict(MEETING, id=key, startLocal="2026-12-21T" + start, endLocal="2026-12-21T" + end)

        self.state(block("a", "09:00", "14:00"), block("b", "10:00", "11:00"),
                   block("c", "12:00", "13:00"), block("d", "12:00", "13:00"))
        width = lambda key: self.el(f'#events [data-id="{key}"]').bounding_box()["width"]
        self.assertAlmostEqual(width("a"), width("b"), delta=1)
        self.el("[data-view=monitor]").click()
        self.assertGreater(width("b"), 1.9 * width("a"))
        self.assertAlmostEqual(width("c"), width("d"), delta=1)
        self.assertFalse(self.el("#events .past").count())
        self.page.clock.fast_forward(3600_000)
        self.assertEqual("b", self.el("#events .past").get_attribute("data-id"))
        self.el("#day-next").click()
        self.assertFalse(self.el("#events .past").count())

    def test_monitor_filter_only_changes_strip_and_survives_reload(self):
        dinner = dict(MEETING, id="d", calendarId=HOME["id"], subject="Ужин",
                      startLocal="2026-12-21T18:00", endLocal="2026-12-21T19:00")
        snapshot = dict(calendars=[CALENDAR, HOME], events=[MEETING, dinner])
        self.receive("state", snapshot)
        self.el("[data-view=monitor]").click()
        current = self.el("#monitor-current-title")
        self.assertEqual("Совещание", current.inner_text())
        self.receive("accounts", {})
        self.el(".settings-nav [data-section=monitor]").press("Enter")
        mode = self.el("#monitor-calendar-mode")
        self.assertEqual("visible", mode.input_value())
        mode.select_option("selected")
        self.assertTrue(self.el("#monitor-event").is_disabled())
        self.assertIn("Календари не выбраны", self.el("#monitor-title").inner_text())
        self.assertEqual("Нет встреч", current.inner_text())
        self.el('#monitor-calendars input[value="icloud:home"]').press("Space")
        self.assertEqual("Ужин", self.el("#monitor-title").inner_text())
        self.assertEqual("Через 7 ч 58 мин", self.el("#monitor-countdown").inner_text())
        self.assertEqual(["Совещание", "Ужин"], self.el(".monitor-agenda strong").all_inner_texts())
        self.assertEqual(2, self.el("#events .ev").count())
        saved = self.sent("saveSettings")[-1]
        self.assertTrue(saved["filterMonitorCalendars"])
        self.assertEqual([HOME["id"]], saved["monitorCalendarIds"])
        self.assertEqual([], saved["hidden"])
        self.assertFalse(self.sent("saveAccounts"))
        self.el("#acc-cancel").click()
        self.el("#monitor-event").click()
        self.assertIn("Ужин", self.el("#insp-body").inner_text())
        self.page.reload()
        self.receive("settings", saved)
        self.receive("state", snapshot)
        self.assertEqual("Ужин", self.el("#monitor-title").inner_text())
        self.el(".monitor-agenda button").first.click()
        self.assertIn("Совещание", self.el("#insp-body").inner_text())
        self.el("[data-plan=back]").click()
        self.receive("accounts", {})
        self.el(".settings-nav [data-section=monitor]").click()
        self.assertTrue(self.el('#monitor-calendars input[value="icloud:home"]').is_checked())
        mode.select_option("visible")
        self.assertEqual("Совещание", current.inner_text())
        mode.select_option("selected")
        self.assertEqual("Нет встреч до 18:00", current.inner_text())
        self.el('#monitor-calendars input[value="exchange:test"]').check()
        self.assertEqual("Совещание", current.inner_text())

    def test_monitor_filter_searches_beyond_agenda_and_respects_hidden(self):
        other = dict(CALENDAR, id="icloud:other", group="iCloud", name="Другой")
        early = [dict(MEETING, calendarId=other["id"], id=str(i), subject=f"Занятие {i}",
                      startLocal=f"2026-12-21T{10+i}:00", endLocal=f"2026-12-21T{11+i}:00")
                 for i in range(6)]
        tomorrow = dict(MEETING, startLocal="2026-12-22T08:00", endLocal="2026-12-22T09:00")
        self.receive("settings", dict(secondMonitor=True, filterMonitorCalendars=True,
                                      monitorCalendarIds=[CALENDAR["id"]]))
        self.receive("state", dict(calendars=[other], events=early))
        self.assertTrue(self.el("#monitor-event").is_disabled())
        self.assertEqual("В выбранных календарях нет встреч", self.el("#monitor-title").inner_text())
        self.assertEqual("Нет встреч", self.el("#monitor-current-title").inner_text())
        self.receive("state", dict(calendars=[other, CALENDAR], events=early, monitorEvents=early + [tomorrow]))
        self.assertEqual("Совещание", self.el("#monitor-title").inner_text())
        self.assertIn("Завтра", self.el("#monitor-countdown").inner_text())
        self.assertEqual([e["subject"] for e in early] + ["Совещание"], self.el(".monitor-agenda strong").all_inner_texts())
        self.el("#toggle-sidebar").click()
        self.el('.cal-row[data-cal="exchange:test"]').click()
        self.assertTrue(self.el("#monitor-event").is_disabled())
        self.assertEqual([CALENDAR["id"]], self.sent("saveSettings")[-1]["monitorCalendarIds"])
        self.el('.cal-row[data-cal="exchange:test"]').click()
        self.assertEqual("Совещание", self.el("#monitor-title").inner_text())

    def test_monitor_date_navigation_does_not_move_clock(self):
        self.receive("settings", dict(secondMonitor=True))
        self.el("#mini-next").click()
        self.assertIn("январь 2027", self.el("#mini-title").text_content())
        self.el('#mini-grid [data-date="2027-01-10"]').click()
        self.page.keyboard.press("ArrowDown")
        self.assertEqual("2027-01-17", self.sent("selectDay")[-1]["date"])
        self.receive("state", dict(events=[], monitorEvents=[MEETING], calendars=[CALENDAR], shownDate="2027-01-17"))
        self.assertIn("17 января", self.el("#day-title").inner_text())
        self.assertIn("Совещание", self.el("#monitor-strip").inner_text())
        self.el("#monitor-current").click()
        self.assertEqual("2026-12-21", self.sent("selectDay")[-1]["date"])
        self.receive("state", dict(events=[MEETING], monitorEvents=[MEETING],
                                   calendars=[CALENDAR], shownDate="2026-12-21"))
        self.assertIn("Совещание", self.el("#insp-body").inner_text())
        self.assertTrue(self.el("#monitor-clock").is_visible())
        self.el("[data-view=year]").click()
        self.assertFalse(self.el("#monitor-clock").is_visible())
        self.el('#year-months [data-date="2026-12-21"]').first.click()
        self.assertTrue(self.el("#monitor-clock").is_visible())
        self.assertFalse(self.sent("saveSettings"))

    def assert_monitor_hours(self, first, end):
        viewport = self.el("#scroller").bounding_box()
        row = self.el(".hour-row").nth(first).bounding_box()
        self.assertAlmostEqual(viewport["y"] + 16, row["y"], delta=1)
        self.assertAlmostEqual(viewport["height"] - 32, (end - first) * row["height"], delta=1)

    def test_monitor_auto_keeps_one_hour_after_last_visible_meeting(self):
        self.page.set_viewport_size(dict(width=1430, height=1253))
        self.receive("settings", dict(secondMonitor=True, hideMonitorNight=False))
        last = dict(MEETING, id="last", startLocal="2026-12-21T18:30", endLocal="2026-12-21T20:00")
        all_day = dict(MEETING, id="day", allDay=True, endLocal="2026-12-22T00:00")
        self.state(last, MEETING, all_day)
        self.assert_monitor_hours(9, 21)
        self.state(dict(last, endLocal="2026-12-21T20:35"), MEETING)
        self.assert_monitor_hours(9, 21 + 35 / 60)
        card = self.el("#events [data-id=last]").bounding_box()
        grid = self.el("#scroller").bounding_box()
        hour = self.el(".hour-row").first.bounding_box()["height"]
        self.assertAlmostEqual(hour, grid["y"] + grid["height"] - 16 - card["y"] - card["height"], delta=1)
        hours = self.el("#monitor-range button")
        self.assertEqual(["Остаток дня", "Весь день", "24 часа"], hours.all_inner_texts())
        self.assertEqual("Остаток дня", self.el("#monitor-range .on").inner_text())
        hours.last.press("Enter")
        self.assert_monitor_hours(0, 24)
        self.assertEqual("24 часа", self.el("#monitor-range .on").inner_text())
        hours.first.click()
        self.assert_monitor_hours(9, 21 + 35 / 60)
        hours.nth(1).click()
        self.assert_monitor_hours(7, 21 + 35 / 60)
        self.state(dict(last, endLocal="2026-12-21T20:50"))
        self.assert_monitor_hours(7, 21 + 50 / 60)
        self.assertFalse(self.el(".hour-label").nth(22).is_visible())
        self.page.clock.fast_forward(11 * 3600_000)
        self.assert_monitor_hours(17, 21 + 50 / 60)
        self.page.clock.fast_forward(3600_000)
        expect(self.el("#nowline")).to_be_in_viewport()
        self.assert_monitor_hours(19, 23)

    def test_monitor_auto_refits_after_dragging_last_meeting(self):
        self.receive("settings", dict(secondMonitor=True))
        last = dict(MEETING, canEdit=True, startLocal="2026-12-21T19:00", endLocal="2026-12-21T20:00")
        self.state(last)
        self.assert_monitor_hours(9, 21)
        box = self.el("#events .ev").bounding_box()
        x, y = box["x"] + 35, box["y"] + 10
        self.page.mouse.move(x, y)
        self.page.mouse.down()
        self.page.mouse.move(x, y + box["height"] / 2)
        self.page.mouse.up()
        edit, = self.sent("updateEvent")
        self.assertTrue(edit["endLocal"].startswith("2026-12-21T20:30"))
        self.state(dict(last, startLocal=edit["startLocal"], endLocal=edit["endLocal"]))
        self.receive("updateResult", dict(ok=True, id=last["id"], operationId=edit["operationId"]))
        self.assert_monitor_hours(9, 21.5)

    def test_monitor_auto_respects_night_events_and_calendar_visibility(self):
        self.receive("settings", dict(secondMonitor=True))
        self.el("#day-next").click()
        self.assert_monitor_hours(7, 22)
        early = dict(MEETING, startLocal="2026-12-22T04:45", endLocal="2026-12-22T05:15")
        late = dict(MEETING, id="late", calendarId=HOME["id"],
                    startLocal="2026-12-22T23:15", endLocal="2026-12-23T01:30")
        evening = dict(MEETING, id="eve", startLocal="2026-12-22T19:00", endLocal="2026-12-22T20:00")
        self.receive("state", dict(calendars=[CALENDAR, HOME], events=[early, late, evening]))
        self.assert_monitor_hours(4, 24)
        for card in self.el("#events .ev").all():
            expect(card).to_be_in_viewport(ratio=0.99)
        self.el("#toggle-sidebar").click()
        self.el('.cal-row[data-cal="icloud:home"]').click()
        self.assert_monitor_hours(4, 21)
        self.el('.cal-row[data-cal="icloud:home"]').click()
        self.assert_monitor_hours(4, 24)
        self.el("#day-next").click()
        expect(self.el("#events [data-id=late]")).to_be_in_viewport(ratio=0.99)
        self.assert_monitor_hours(0, 2.5)

    def test_monitor_night_toggle_fits_tomorrow_and_keeps_boundary_titles(self):
        self.page.set_viewport_size(dict(width=1430, height=1253))
        self.receive("settings", dict(secondMonitor=True, hideMonitorNight=True, expandMonitorHours=True))
        self.el("#day-next").click()
        def event(key, start, end):
            return dict(MEETING, id=key, startLocal="2026-12-22T" + start, endLocal="2026-12-22T" + end)
        self.state(event("early", "05:00", "06:00"), event("edge", "06:15", "07:30"),
                   event("day", "08:00", "08:40"), event("late", "22:00", "23:00"))
        day, full = self.el("[data-range=day]"), self.el("[data-range=full]")
        self.assertFalse(self.el("[data-range=rest]").is_visible())
        self.assert_monitor_hours(0, 24)
        block = self.el("#events [data-id=day]")
        before = block.bounding_box()["height"]
        day.press("Enter")
        self.assert_monitor_hours(7, 22)
        self.assertAlmostEqual(before * 1.6, block.bounding_box()["height"], delta=0.1)
        self.assertEqual("24 часа · 3", full.inner_text())
        self.assertFalse(self.el("#events [data-id=early]").is_visible())
        self.assertFalse(self.el("#events [data-id=late]").is_visible())
        edge = self.el("#events [data-id=edge]")
        self.assertIn("06:15", edge.locator("time").inner_text())
        expect(edge.locator(".ev-title")).to_be_in_viewport(ratio=1)
        full.click()
        self.assert_monitor_hours(0, 24)
        self.assertEqual(4, self.el("#events .ev:visible").count())
        saved = self.sent("saveSettings")[-1]
        self.assertTrue(saved["expandMonitorHours"] and saved["hideMonitorNight"])
        self.page.reload()
        self.receive("settings", saved)
        self.el("#day-next").click()
        self.assert_monitor_hours(0, 24)
        self.el("[data-range=day]").click()
        self.assert_monitor_hours(7, 22)

    def test_monitor_night_settings_survive_restart_without_changing_day(self):
        self.receive("settings", dict(zoom=1.25))
        self.assertFalse(self.el("#monitor-range").is_visible())
        self.receive("accounts", {})
        self.el(".settings-nav [data-section=monitor]").click()
        start, end = self.el("#monitor-day-start"), self.el("#monitor-day-end")
        self.assertTrue(start.is_hidden() and end.is_hidden())
        self.assertTrue(self.el("#monitor-auto-note").is_visible())
        self.el("#monitor-hide-night").check()
        start.select_option("8")
        end.select_option("21")
        self.assertTrue(start.locator("[value='21']").is_disabled())
        self.assertTrue(end.locator("[value='8']").is_disabled())
        self.el("#acc-cancel").click()
        self.assertAlmostEqual(64.75 * 1.25, self.page.evaluate("HOUR"))
        self.el("[data-view=monitor]").click()
        saved = self.sent("saveSettings")[-1]
        self.assertTrue(saved["hideMonitorNight"])
        self.assertEqual((8, 21), (saved["monitorDayStart"], saved["monitorDayEnd"]))
        self.page.reload()
        self.receive("settings", saved)
        self.state(MEETING)
        self.el("[data-range=day]").click()
        self.assert_monitor_hours(8, 21)
        self.el("#day-next").click()
        self.page.set_viewport_size(dict(width=1100, height=600))
        self.page.clock.run_for(120)
        self.assert_monitor_hours(8, 21)
        self.el("[data-range=full]").click()
        self.assert_monitor_hours(0, 24)
        self.el("[data-range=day]").click()
        self.assert_monitor_hours(8, 21)
        self.el("[data-view=day]").click()
        self.assertAlmostEqual(64.75 * 1.25, self.page.evaluate("HOUR"))
        self.assertFalse(self.sent("saveAccounts"))

    def test_monitor_night_today_keeps_countdown_and_opens_late_event(self):
        self.page.set_viewport_size(dict(width=1430, height=1253))
        self.receive("settings", dict(secondMonitor=True, hideMonitorNight=True))
        self.state(dict(MEETING, startLocal="2026-12-21T23:00", endLocal="2026-12-21T23:45"))
        self.assert_monitor_hours(9, 22)
        self.assertEqual("23:00", self.el("#monitor-time").inner_text())
        self.assertFalse(self.el("#events .ev").is_visible())
        self.el("#monitor-event").click()
        self.page.clock.run_for(100)
        expect(self.el("#events .ev.selected")).to_be_in_viewport()
        self.assertIn("Совещание", self.el("#insp-body").inner_text())
        self.el("#day-today").click()
        self.assert_monitor_hours(9, 22)
        self.page.clock.fast_forward(12 * 3600_000)
        self.assert_monitor_hours(7, 22)
        self.assertFalse(self.el("[data-range=rest]").is_visible())
        self.el("[data-range=full]").click()
        self.assert_monitor_hours(0, 24)
        self.el("[data-range=day]").click()
        self.page.clock.fast_forward(2 * 3600_000)
        self.assertIn("22 декабря", self.el("#day-title").inner_text())
        self.assert_monitor_hours(7, 22)

    def test_monitor_night_drawing_uses_real_clock_time(self):
        self.receive("settings", dict(secondMonitor=True, hideMonitorNight=True))
        self.el("#day-next").click()
        row = self.el(".hour-row").nth(9).bounding_box()
        self.page.mouse.move(200, row["y"])
        self.page.mouse.down()
        self.page.mouse.move(200, row["y"] + row["height"] / 2)
        self.page.mouse.up()
        self.assertEqual("09:00", self.el("#new-start").input_value())
        self.assertEqual("09:30", self.el("#new-end").input_value())
        self.el("#new-cancel").click()
        self.assertFalse(self.sent("createEvent"))

    def test_monitor_full_day_and_time_search(self):
        self.receive("settings", dict(expandMonitorHours=True))
        self.el("[data-view=monitor]").click()
        self.assertEqual(0, self.page.evaluate("scroller.scrollTop"))
        self.assertLessEqual(self.page.evaluate("scroller.scrollHeight - scroller.clientHeight"), 1)
        self.state(dict(MEETING, subject="Изменение"))
        self.assertEqual(0, self.page.evaluate("scroller.scrollTop"))
        self.el("[data-range=rest]").click()
        self.assertGreater(self.page.evaluate("scroller.scrollTop"), 0)
        self.assertFalse(self.el(".plan-slot").count())
        self.el("#monitor-find").click()
        self.el(".plan-slot").first.click()
        self.assertEqual("11:00", self.el("#new-start").input_value())
        self.el("#new-cancel").click()
        self.assertTrue(self.el("#monitor-strip").is_visible())
        self.assertFalse(self.sent("createEvent") or self.sent("respond"))

    def test_date_after_switch_and_midnight(self):
        self.next_day()
        self.next_day()
        self.new_event()
        self.page.evaluate("window.dispatchEvent(new Event('blur'))")
        self.page.clock.fast_forward(120_100)
        self.page.evaluate("window.dispatchEvent(new Event('focus'))")
        self.assertIn("23 декабря", self.el("#day-title").inner_text())
        self.page.clock.fast_forward(14 * 3600_000)
        self.el("#new-subject").press("Enter")
        event, = self.sent("createEvent")
        for field in ["startLocal", "endLocal"]:
            self.assertTrue(event[field].startswith("2026-12-23T"))

    def test_single_submission_even_during_poll_and_manual_retry(self):
        self.new_event()
        field = self.el("#new-subject")
        field.press("Enter")
        field.press("Enter")
        self.state(MEETING)
        field.press("Enter")
        field.press("Escape")
        self.assertEqual(1, len(self.sent("createEvent")))
        self.assertTrue(self.el("#new-save").is_disabled())
        first = self.sent("createEvent")[-1]["operationId"]
        self.receive("createResult", dict(ok=False, message="Ошибка", operationId=first))
        self.assertEqual("Черновик", field.input_value())
        self.el("#new-save").click()
        second = self.sent("createEvent")[-1]["operationId"]
        self.assertNotEqual(first, second)
        self.receive("createResult", dict(ok=True, operationId=first))
        self.assertTrue(self.el("#new-save").is_disabled())
        self.receive("createResult", dict(ok=True, operationId=second))
        self.assertEqual(2, len(self.sent("createEvent")))
        self.assertFalse(self.el("#new-overlay").is_visible())
        expect(self.el("#ghost")).to_be_hidden()
        expect(self.el("#toast")).to_have_text("Событие создано")

    def test_cancel_with_enter_and_idle_return(self):
        self.next_day()
        self.new_event()
        self.el("#new-cancel").press("Enter")
        self.assertFalse(self.sent("createEvent"))
        self.page.evaluate("window.dispatchEvent(new Event('blur'))")
        self.page.clock.fast_forward(120_100)
        self.assertIn("21 декабря", self.el("#day-title").inner_text())

    def test_selection_refresh_hide_delete_and_navigation(self):
        self.el("#events .ev").click()
        self.state(dict(MEETING, joinUrl="https://example.com/new", endLocal="2026-12-21T11:30:00"))
        self.assertIn("11:30", self.el("#events").inner_text())
        self.assertIn("11:30", self.el("#insp-body").inner_text())
        self.assertEqual("https://example.com/new", self.el("#insp-body a").get_attribute("href"))
        self.el(".cal-row").click()
        self.assertFalse(self.el("#insp-status").is_visible())
        self.el(".cal-row").click()
        self.el("#events .ev").click()
        self.state()
        self.assertFalse(self.el("#insp-body a").count())
        self.state(MEETING)
        self.el("#events .ev").click()
        self.next_day()
        self.assertFalse(self.el("#insp-status").is_visible())
        self.assertFalse(self.el("#insp-body a").count())

    def test_edit_survives_refresh(self):
        own = dict(MEETING, canRespond=False, canEdit=True)
        self.state(own)
        self.el("#events .ev").click()
        self.el("#edit-open").click()
        self.el("#edit-subject").fill("Мой текст")
        self.state(dict(own, subject="Обновление"))
        self.assertEqual("Мой текст", self.el("#edit-subject").input_value())
        self.el("#edit-cancel").click()
        self.assertEqual("Обновление", self.el(".insp-title").inner_text())

    def test_edit_only_subject_preserves_original_revision_text_and_seconds(self):
        own = dict(MEETING, canRespond=False, canEdit=True, body="  Подробности\r\n  ",
                   startLocal="2026-12-21T10:00:30", endLocal="2026-12-21T11:00:45")
        self.state(own)
        self.el("#events .ev").click()
        self.el("#edit-open").click()
        self.state(dict(own, revision="changed"))
        self.el("#edit-subject").fill("Другая тема")
        self.el("#edit-save").click()
        edit, = self.sent("updateEvent")
        self.assertEqual("first", edit["revision"])
        self.assertEqual("Другая тема", edit["subject"])
        self.assertFalse({"body", "startLocal", "endLocal", "attendees"}.intersection(edit))
        self.receive("updateResult", dict(operationId="foreign", ok=True))
        expect(self.el("#edit-save")).to_be_disabled()
        self.receive("updateResult", dict(operationId=edit["operationId"], ok=False, message="Конфликт"))
        expect(self.el("#edit-error")).to_have_text("Конфликт")
        expect(self.el("#edit-subject")).to_be_editable()
        expect(self.el("#edit-subject")).to_have_value("Другая тема")

    def test_edit_and_move_with_new_time_respect_both_window_edges(self):
        item = dict(MEETING, canEdit=True, canRespond=False, canMove=True, canCopy=True)
        self.receive("state", dict(calendars=[CALENDAR, dict(HOME, canCreate=True)], events=[item],
                                   loadedFrom="2026-12-21T09:00", loadedTo="2026-12-21T12:00"))
        self.el("#events .ev").click()
        self.el("#edit-open").click()
        self.el("#edit-start-time").fill("08:45")
        self.el("#edit-save").click()
        expect(self.el("#edit-error")).to_contain_text("загруженном периоде")
        self.el("#edit-calendar .picker-value").click()
        self.el('#edit-calendar [data-id="icloud:home"]').click()
        self.el("#edit-start-time").fill("11:15")
        self.el("#edit-save").click()
        expect(self.el("#edit-error")).to_contain_text("загруженном периоде")
        self.assertFalse(self.sent("updateEvent"))
        self.assertFalse(self.sent("previewTransfer"))
        self.el("#edit-start-time").fill("11:00")
        self.el("#edit-save").click()
        self.transfer_preview()
        self.el("#transfer-move").click()
        edit, = self.sent("updateEvent")
        self.assertEqual(HOME["id"], edit["calendarId"])
        self.assertEqual("2026-12-21T12:00:00", edit["endLocal"])

    def test_drag_outside_loaded_range_returns_to_original_position(self):
        item = dict(MEETING, canEdit=True, canRespond=False)
        self.receive("state", dict(calendars=[CALENDAR], events=[item],
                                   loadedFrom="2026-12-20T08:00", loadedTo="2026-12-21T11:15"))
        card = self.el("#events .ev")
        box = card.bounding_box()
        x, y = box["x"] + 25, box["y"] + 15
        self.page.mouse.move(x, y)
        self.page.mouse.down()
        self.page.mouse.move(x, y + box["height"] / 2)
        self.page.mouse.up()
        self.assertFalse(self.sent("updateEvent"))
        self.assertAlmostEqual(box["y"], card.bounding_box()["y"], delta=1)
        expect(self.el("#toast")).to_contain_text("загруженном периоде")

    def test_editing_one_occurrence_checks_range_before_notify_question(self):
        item = dict(MEETING, canEdit=True, canRespond=False, recurring=True,
                    attendees=[dict(name="Тест", email="test@example.com")])
        self.receive("state", dict(calendars=[CALENDAR], events=[item],
                                   loadedFrom="2026-12-20T08:00", loadedTo="2026-12-21T11:15"))
        self.el("#events .ev").click()
        self.el("#edit-open").click()
        self.el("#edit-start-time").fill("11:30")
        self.el("#edit-save").click()
        self.el("#scope-one").click()
        expect(self.el("#edit-error")).to_contain_text("загруженном периоде")
        expect(self.el("#edit-notify-overlay")).to_be_hidden()
        self.assertFalse(self.sent("updateEvent"))

    def test_confirmed_edit_with_failed_reread_disables_stale_actions(self):
        item = dict(MEETING, canEdit=True, canRespond=False)
        self.state(item)
        self.el("#events .ev").click()
        self.el("#edit-open").click()
        self.el("#edit-subject").fill("Исправленная тема")
        self.el("#edit-save").click()
        command, = self.sent("updateEvent")
        self.receive("updateResult", dict(ok=True, operationId=command["operationId"]))
        self.state(item)
        self.receive("syncStatus", dict(sources=[dict(group="Exchange", failed=True,
                                                       fullSuccessUtc="2026-12-21T06:00:00Z")]))
        self.el("#events .ev").click()
        self.el("#events .ev").click(button="right")
        expect(self.el("#event-menu")).to_be_hidden()
        expect(self.el("#edit-open, #edit-save, .plan-join, #insp-body a")).to_have_count(0)
        expect(self.el("#day-overview")).to_contain_text("Изменение сохранено")
        self.state(dict(item, revision="second", subject="Исправленная тема"))
        self.el("#events .ev").click()
        expect(self.el("#edit-open")).to_be_visible()
        expect(self.el(".insp-title")).to_have_text("Исправленная тема")

    def test_delete_icloud_requires_scope_and_waits_for_matching_reply(self):
        item = dict(MEETING, calendarId=HOME["id"], canRespond=False, recurring=True)
        self.receive("state", dict(calendars=[dict(HOME, canCreate=True)], events=[item]))
        self.el("#events .ev").click(button="right")
        self.el("#event-delete").click()
        expect(self.el("#delete-confirm")).to_be_disabled()
        expect(self.el('#delete-scope input:checked')).to_have_count(0)
        self.el('#delete-scope input[value="one"]').check()
        self.el("#delete-confirm").click()
        first, = self.sent("deleteEvent")
        self.assertEqual(("a", "first", False), (first["id"], first["revision"], first["wholeSeries"]))
        expect(self.el("#delete-cancel")).to_be_disabled()
        self.page.mouse.click(10, 10)
        expect(self.el("#delete-overlay")).to_be_visible()
        self.receive("deleteResult", dict(ok=False, message="Сбой", operationId=first["operationId"]))
        expect(self.el("#delete-error")).to_have_text("Сбой")
        expect(self.el("#events .ev.deleting")).to_have_count(0)
        self.el('#delete-scope input[value="series"]').check()
        expect(self.el("#delete-confirm")).to_have_text("Удалить весь ряд")
        self.el("#delete-confirm").click()
        second = self.sent("deleteEvent")[-1]
        self.assertTrue(second["wholeSeries"])
        self.receive("deleteResult", dict(ok=True, operationId=first["operationId"]))
        expect(self.el("#delete-overlay")).to_be_visible()
        expect(self.el("#events .ev.deleting")).to_have_count(1)
        self.receive("deleteResult", dict(ok=True, operationId=second["operationId"]))
        expect(self.el("#delete-overlay")).to_be_hidden()
        expect(self.el("#events .ev.deleting")).to_have_count(0)

    def test_delete_permission_rechecked_when_calendar_changes(self):
        self.el("#events .ev").click(button="right")
        expect(self.el("#event-delete")).to_be_visible()
        self.state(dict(MEETING, canDelete=False))
        expect(self.el("#event-menu")).to_be_hidden()
        self.el("#events .ev").click(button="right")
        expect(self.el("#event-join")).to_be_visible()
        expect(self.el("#event-delete")).to_be_hidden()
        self.assertFalse(self.sent("deleteEvent"))

    def test_pending_drag_blocks_other_writes_but_preserves_new_selection(self):
        item = dict(MEETING, canRespond=False, canEdit=True)
        other = dict(item, id="b", subject="Другая встреча", startLocal="2026-12-21T13:00",
                     endLocal="2026-12-21T14:00")
        self.state(item, other)
        box = self.el("#events .ev").first.bounding_box()
        x, y = box["x"] + 25, box["y"] + 15
        self.page.mouse.move(x, y)
        self.page.mouse.down()
        self.page.mouse.move(x, y + box["height"] / 2)
        self.page.mouse.up()
        edit, = self.sent("updateEvent")
        self.assertEqual(item["revision"], edit["revision"])
        self.page.clock.run_for(20)
        self.el("#events .ev").last.click()
        self.el("#edit-open").click()
        expect(self.el("#edit-save")).to_have_count(0)
        self.receive("updateResult", dict(ok=True, id=item["id"], operationId=edit["operationId"]))
        expect(self.el(".insp-title")).to_have_text(other["subject"])
        self.el("#edit-open").click()
        expect(self.el("#edit-subject")).to_have_value(other["subject"])

    def test_pending_reminder_cannot_replace_a_new_selection_or_write(self):
        item = dict(MEETING, canSetReminders=True, reminders=[15])
        other = dict(item, id="b", subject="Ещё одна", startLocal="2026-12-21T13:00",
                     endLocal="2026-12-21T14:00")
        self.state(item, other)
        for card in [self.el("#events .ev").first, self.el("#events .ev").last]:
            card.click()
            self.el(".rem-pick .rem").click()
            self.el('.rem-pick [data-minutes="5"]').click()
        sent, = self.sent("setReminders")
        self.assertEqual(("a", "first", [5]), (sent["id"], sent["revision"], sent["reminders"]))
        self.receive("remindersResult", dict(ok=True, id=item["id"], operationId=sent["operationId"]))
        expect(self.el(".insp-title")).to_have_text(other["subject"])

    def test_move_blocks_update_and_session_reset_invalidates_request(self):
        item = dict(MEETING, canEdit=True, canRespond=False, canMove=True, canCopy=True)
        self.receive("state", dict(calendars=[CALENDAR, dict(HOME, canCreate=True)], events=[item]))
        self.el("#events .ev").click(button="right")
        self.el('.menu-sub[data-part="move"]').hover()
        self.el("[data-move]").click()
        self.transfer_preview()
        self.el("#transfer-move").click()
        move, = self.sent("moveEvent")
        self.assertEqual(("a", "first", HOME["id"]), (move["id"], move["revision"], move["calendarId"]))
        self.assertFalse(move["wholeSeries"])
        self.receive("accounts", {})
        self.el(".settings-nav [data-section=updates]").click()
        self.receive("updateStatus", dict(state="ready", running="1.5.2", version="1.6.0"))
        self.el("#update-install").click()
        self.assertFalse(self.sent("installUpdate"))
        self.receive("resetSession", None)
        expect(self.el(".overlay.open, #events .ev, .cal-row, .insp-title, .plan-slot")).to_have_count(0)
        expect(self.el('a[href]')).to_have_count(0)
        self.state(dict(item, id="b", subject="Новая учётная запись"))
        self.el("#events .ev").click()
        self.receive("moveResult", dict(ok=True, id=item["id"], operationId=move["operationId"]))
        expect(self.el(".insp-title")).to_have_text("Новая учётная запись")

    def test_move_series_requires_explicit_confirmation(self):
        item = dict(MEETING, canEdit=True, canRespond=False, recurring=True, canMove=True, canCopy=True)
        self.receive("state", dict(calendars=[CALENDAR, dict(HOME, canCreate=True)], events=[item]))
        for confirm in [False, True]:
            self.el("#events .ev").click(button="right")
            self.el('.menu-sub[data-part="move"]').hover()
            self.el("[data-move]").click()
            self.transfer_preview()
            expect(self.el("#transfer-dialog")).to_contain_text(HOME["name"])
            expect(self.el("#transfer-series")).not_to_be_checked()
            expect(self.el("#transfer-move")).to_be_disabled()
            expect(self.el("#transfer-cancel")).to_be_focused()
            self.assertFalse(self.sent("moveEvent"))
            if confirm:
                self.el("#transfer-series").check()
                self.el("#transfer-move").click()
            else:
                self.page.keyboard.press("Escape")
        command, = self.sent("moveEvent")
        self.assertTrue(command["wholeSeries"])
        self.assertEqual(item["revision"], command["revision"])

    def test_calendar_without_delete_permission_allows_edit_but_not_move(self):
        item = dict(MEETING, canEdit=True, canDelete=False, canRespond=False)
        self.receive("state", dict(calendars=[CALENDAR, dict(HOME, canCreate=True)], events=[item]))
        self.el("#events .ev").click(button="right")
        expect(self.el(".menu-sub[data-part=move]")).to_be_hidden()
        self.el("#edit-open").click()
        self.assertTrue(self.el("#edit-calendar").evaluate("el => el.inert"))
        expect(self.el("#edit-subject")).to_be_editable()

    def test_reset_erases_edit_draft_and_cancels_pending_invitation(self):
        self.el("#events .ev").click()
        self.el("#my-status").click()
        self.el("#status-menu [data-response=accepted]").click()
        expect(self.el("#notify-overlay")).to_be_visible()
        self.receive("resetSession", None)
        self.page.clock.fast_forward(6000)
        self.assertFalse(self.sent("respond"))
        self.state(dict(MEETING, canRespond=False, canEdit=True))
        self.el("#events .ev").click()
        self.el("#edit-open").click()
        self.el("#edit-subject").fill("Старый черновик")
        self.receive("resetSession", None)
        expect(self.el("#edit-subject, a[href], #events .ev, #edit-save")).to_have_count(0)
        self.assertNotIn(MEETING["subject"], self.el("body").text_content())

    def test_creation_loses_write_access_without_silent_calendar_switch(self):
        self.receive("state", dict(calendars=[CALENDAR, dict(HOME, canCreate=True)], events=[]))
        self.new_event()
        self.el("#new-calendar .picker-value").click()
        self.el('#new-calendar [data-id="icloud:home"]').click()
        self.receive("state", dict(calendars=[CALENDAR, HOME], events=[]))
        expect(self.el("#new-calendar .picker-value")).to_have_text("Выбери календарь")
        self.el("#new-save").click()
        self.assertFalse(self.sent("createEvent"))
        self.el("#new-calendar .picker-value").click()
        self.el('#new-calendar [data-id="exchange:test"]').click()
        self.el("#new-save").click()
        command, = self.sent("createEvent")
        self.assertEqual(CALENDAR["id"], command["calendarId"])

    def test_inbox_counts_all_conflicts_from_compact_response(self):
        invitation = dict(MEETING, conflictCount=4, conflicts=[dict(calendarId=CALENDAR["id"], subject="Занято")])
        self.receive("state", dict(events=[invitation], calendars=[CALENDAR], inbox=[invitation]))
        self.el("#open-inbox").click()
        expect(self.el(".invitation")).to_contain_text("«Занято» и ещё 3")

    def test_password_must_match_login_and_is_cleared_on_close(self):
        profile = dict(exchange=dict(server="mail.example.com", userName="test", hasPassword=True),
                       icloud=dict(userName="home@example.com", hasPassword=True))
        self.receive("accounts", profile)
        expect(self.el('.settings-content[data-section="accounts"] .dialog-section')).to_have_text(["Exchange", "iCloud"])
        self.el("#acc-ews-pass").fill(" test ")
        self.el("#acc-ews-server").fill("other.example.com")
        self.el("#acc-test").click()
        self.assertFalse(self.sent("testAccounts"))
        expect(self.el("#acc-ews-pass")).to_have_value("")
        expect(self.el("#acc-error")).to_contain_text("Exchange")
        self.el("#acc-ews-pass").fill(" test ")
        self.el("#acc-icloud-user").fill("other@example.com")
        self.el("#acc-save").click()
        self.assertFalse(self.sent("saveAccounts"))
        expect(self.el("#acc-error")).to_contain_text("Apple ID")
        self.el("#acc-icloud-pass").fill("new")
        self.el("#acc-save").click()
        saved, = self.sent("saveAccounts")
        self.assertEqual(set(saved), {"exchange", "icloud"})
        self.assertEqual(" test ", saved["exchange"]["password"])
        self.receive("accountsResult", dict(ok=True, close=True))
        for field in ["#acc-ews-pass", "#acc-icloud-pass"]:
            expect(self.el(field)).to_have_value("")
        self.receive("accounts", profile)
        self.el("#acc-ews-pass").fill("x")
        self.el("#acc-cancel").click()
        expect(self.el("#acc-ews-pass")).to_have_value("")

    def test_create_at_2355_sets_tomorrows_end(self):
        self.page.clock.fast_forward(13 * 3600_000 + 53 * 60_000)
        self.new_event()
        expect(self.el("#new-next-day")).to_be_checked()
        expect(self.el("#new-end-label")).to_contain_text("22 декабря")
        self.el("#new-next-day").uncheck()
        self.el("#new-save").click()
        self.assertFalse(self.sent("createEvent"))
        self.el("#new-next-day").check()
        self.el("#new-save").click()
        event, = self.sent("createEvent")
        self.assertEqual("2026-12-21T23:55:00", event["startLocal"])
        self.assertEqual("2026-12-22T00:55:00", event["endLocal"])
        self.assertFalse(event["fromSearch"])

    def test_drag_to_midnight_saves_exact_end_of_day(self):
        self.receive("settings", dict(secondMonitor=True, expandMonitorHours=True))
        row = self.el(".hour-row").last.bounding_box()
        self.page.mouse.move(200, row["y"])
        self.page.mouse.down()
        self.page.mouse.move(200, row["y"] + row["height"] - 1)
        self.page.mouse.up()
        expect(self.el("#new-next-day")).to_be_checked()
        self.el("#new-subject").fill("До полуночи")
        self.el("#new-save").click()
        event, = self.sent("createEvent")
        self.assertEqual("2026-12-21T23:00:00", event["startLocal"])
        self.assertEqual("2026-12-22T00:00:00", event["endLocal"])

    def test_create_requires_loaded_range_even_if_draft_was_opened_earlier(self):
        self.new_event()
        self.receive("state", dict(calendars=[CALENDAR], events=[], loadedFrom="2026-12-14T10:00",
                                   loadedTo="2026-12-21T10:30"))
        self.el("#new-save").click()
        expect(self.el("#new-error")).to_contain_text("загруженном периоде")
        self.el("#new-end").fill("10:30")
        self.el("#new-cancel").click()
        self.next_day()
        self.el("#new-event").click()
        expect(self.el("#new-overlay")).to_be_hidden()
        self.assertFalse(self.sent("createEvent"))

    def test_unchanged_snapshot_and_title_do_not_rebuild_grid(self):
        self.el("#events .ev").click()
        self.page.evaluate("""() => {
            window.saved = [document.querySelector('.cal-row'), document.querySelector('#events .ev')];
        }""")
        self.state(MEETING)
        self.receive("state", dict(events=[dict(MEETING, subject="Новая тема")], calendars=[CALENDAR],
                                   loadedFrom="2026-12-14T10:00", loadedTo="2027-02-10T10:00"))
        self.assertTrue(self.page.evaluate("saved.every(node => node.isConnected)"))
        expect(self.el(".ev.selected .ev-title")).to_have_text("Новая тема")
        expect(self.el("#events .ev")).to_have_attribute("title", "10:00 — 11:00\nНовая тема")
        expect(self.el(".insp-title")).to_have_text("Новая тема")

    def test_exchange_error_and_new_response(self):
        self.el("#events .ev").click()
        self.el("#my-status").click()
        self.el("#status-menu [data-response=accepted]").click()
        self.invitation_details()
        self.el("#notify-no").click()
        self.assertFalse(self.sent("respond")[0]["notify"])
        self.assertEqual(MEETING["revision"], self.sent("respond")[0]["revision"])
        self.receive("respondFailed", dict(id="a", message="Exchange не подтвердил ответ",
                                           operationId=self.sent("respond")[0]["operationId"]))
        self.assertIn("не подтвердил", self.el("#toast").inner_text())
        self.assertFalse(self.el("#my-status.status-sending").count())
        self.assertIn("Нет ответа", self.el("#my-status").inner_text())
        self.state(dict(MEETING, response="accepted"))
        self.assertIn("Принято", self.el("#my-status").inner_text())

    def test_midnight_and_exclusive_end(self):
        night = dict(MEETING, startLocal="2026-12-21T23:00:00", endLocal="2026-12-22T01:00:00")
        trip = dict(MEETING, id="b", subject="Отпуск", allDay=True, canRespond=False,
                    startLocal="2026-12-20T00:00:00", endLocal="2026-12-23T00:00:00")
        self.state(night, trip)
        self.assertEqual("23:00", self.el("#events .ev-start").inner_text())
        self.assertEqual("до 24:00", self.el("#events .ev-end").inner_text())
        self.assertFalse(self.el(".allday-item .ev-start, .allday-item .ev-hour").count())
        self.next_day()
        self.assertEqual("00:00", self.el("#events .ev-start").inner_text())
        self.assertEqual("до 01:00", self.el("#events .ev-end").inner_text())
        self.assertFalse(self.el("#nowline").is_visible())
        self.assertFalse(self.el("#events .ev-now").is_visible())
        self.assertEqual("0px", self.el("#events .ev").evaluate("el => el.style.top"))
        self.el(".allday-item").click()
        self.assertIn("22 декабря", self.el("#insp-body").inner_text())
        self.next_day()
        self.assertFalse(self.el(".ev").count())
        self.assertFalse(self.el(".insp-title").count())

    def test_all_day_with_offset_and_new_link_only(self):
        self.el("#events .ev").click(button="right")
        self.state(dict(MEETING, joinUrl="https://example.com/replaced"))
        self.assertFalse(self.el("#event-menu").is_visible())
        self.assertEqual("https://example.com/replaced", self.el("#insp-body a").get_attribute("href"))
        self.state(dict(MEETING, allDay=True, startLocal="2026-12-21T01:00:00", endLocal="2026-12-22T01:00:00"))
        self.assertTrue(self.el(".allday-item").is_visible())
        self.next_day()
        self.assertFalse(self.el(".allday-item").count())

    def test_next_meeting_countdown_join_and_local_reminder(self):
        future = dict(MEETING, startLocal="2026-12-21T10:10:00")
        self.state(future, dict(MEETING, id="declined", response="declined"),
                   dict(MEETING, id="past", endLocal="2026-12-21T10:02:00"))
        panel = self.el("#day-overview")
        self.assertIn("Через 8 мин", panel.inner_text())
        self.page.clock.fast_forward(60_000)
        self.assertIn("Через 7 мин", panel.inner_text())
        self.el(".plan-join").click()
        self.assertEqual([MEETING["joinUrl"]], self.sent("openLink"))
        remind = self.el("[data-plan=remind]")
        remind.click()
        self.assertTrue(remind.is_disabled())
        self.assertEqual([dict(id="a", enabled=True)], self.sent("localReminder"))
        self.receive("localReminderResult", dict(ok=True, enabled=True, id="a", atStart=True, localStarts=["a"]))
        self.assertEqual("true", remind.get_attribute("aria-pressed"))
        remind.click()
        self.assertEqual(dict(id="a", enabled=False), self.sent("localReminder")[-1])
        self.receive("localReminderResult", dict(ok=True, enabled=False, id="a", atStart=True, localStarts=[]))
        self.assertEqual("false", remind.get_attribute("aria-pressed"))
        self.state(dict(future, reminders=[0]))
        self.assertTrue(remind.is_disabled())
        self.page.clock.fast_forward(7 * 60_000)
        self.assertIn("Идёт сейчас", panel.inner_text())
        self.assertFalse(remind.count())
        self.assertFalse(self.sent("setReminders") or self.sent("respond"))

    def test_free_time_merges_overlaps_and_checks_hidden_calendars(self):
        hidden = dict(CALENDAR, id="private", group="iCloud")
        self.receive("settings", dict(hidden=["private"]))

        def block(key, a, b, **kwargs):
            return dict(MEETING, id=key, startLocal="2026-12-21T" + a, endLocal="2026-12-21T" + b, **kwargs)

        items = [block("other", "11:00", "11:31", calendarId="private"),
                 block("inner", "11:10", "11:30"), block("overlap", "11:30", "12:00"),
                 block("lunch", "13:00", "13:30"), block("evening", "15:15", "17:30"),
                 block("declined", "10:00", "18:00", response="declined"),
                 block("free", "10:30", "14:00", busy=False)]
        self.receive("state", dict(events=items, calendars=[CALENDAR, hidden]))
        self.assertFalse(self.el("#events [data-id=other]").count())

        def slots():
            return self.el(".plan-slot").evaluate_all("list => list.map(x => x.dataset.min)")

        self.assertEqual(["615", "720", "810"], slots())
        self.el("[data-plan=length][data-min='60']").click()
        self.assertEqual(["720", "810"], slots())
        self.el("[data-plan=length][data-min='90']").click()
        self.assertEqual(["810"], slots())
        self.el("[data-plan=length][data-min='30']").click()
        self.state(block("end", "10:00", "17:30"))
        self.assertEqual(["1050"], slots())
        self.next_day()
        self.assertEqual(["600"], slots())
        self.state(dict(MEETING, allDay=True, startLocal="2026-12-21T00:00", endLocal="2026-12-23T00:00"))
        self.assertEqual([], slots())
        self.assertIn("нет свободного окна", self.el("#free-time").inner_text())

    def test_free_time_draft_rechecks_after_sync_before_save(self):
        self.el("[data-plan=length][data-min='60']").click()
        self.el(".plan-slot").first.click()
        self.assertEqual("11:00", self.el("#new-start").input_value())
        self.assertEqual("12:00", self.el("#new-end").input_value())
        self.el("#new-subject").fill("Задача")
        self.assertFalse(self.sent("createEvent"))
        self.state(dict(MEETING, endLocal="2026-12-21T11:30:00"))
        self.assertIn("занято", self.el("#slot-warning").inner_text())
        self.el("#new-save").click()
        self.assertFalse(self.sent("createEvent"))
        self.el("#new-start").fill("11:30")
        self.assertFalse(self.el("#slot-warning").is_visible())
        self.el("#new-save").click()
        created, = self.sent("createEvent")
        self.assertTrue(created["startLocal"].startswith("2026-12-21T11:30"))
        self.assertTrue(created["fromSearch"])

    def test_search_distant_day_requires_fresh_full_data_and_no_source_errors(self):
        source = dict(group="Exchange", lastSuccessUtc="2026-12-21T06:02:00Z",
                      fullSuccessUtc="2026-12-21T05:51:00Z")
        self.receive("syncStatus", dict(sources=[source]))
        self.assertTrue(self.el(".plan-slot").count())
        self.el('#mini-grid [data-date="2026-12-28"]').click()
        expect(self.el(".plan-slot")).to_have_count(0)
        self.el('[data-plan="refresh"]').click()
        self.assertEqual(1, len(self.sent("refresh")))
        source.update(fullSuccessUtc=source["lastSuccessUtc"])
        self.receive("syncStatus", dict(sources=[source]))
        self.receive("refreshDone", dict(ok=True))
        self.el(".plan-slot").first.click()
        self.el("#new-subject").fill("План")
        self.receive("syncStatus", dict(sources=[dict(source, failed=True)]))
        self.el("#new-save").click()
        expect(self.el("#slot-warning")).to_be_visible()
        self.assertFalse(self.sent("createEvent"))
        self.el("#new-cancel").click()
        expect(self.el(".plan-slot")).to_have_count(0)
        self.new_event()
        self.el("#new-save").click()
        direct, = self.sent("createEvent")
        self.assertFalse(direct["fromSearch"])

    def test_missing_stale_or_partial_data_do_not_propose_free_time(self):
        cloud = dict(group="iCloud")
        self.receive("syncStatus", dict(sources=[cloud]))
        self.assertFalse(self.el(".plan-slot").count())
        self.assertIn("Нет полных данных", self.el("#free-time").inner_text())
        self.el(".sync-label[data-source=iCloud]").click()
        self.assertIn("Синхронизация", self.el("#panel-head").inner_text())
        self.el("[data-plan=refresh]").click()
        self.assertTrue(self.el("[data-plan=refresh]").is_disabled())
        self.assertEqual(1, len(self.sent("refresh")))
        self.receive("refreshDone", dict(ok=True))
        cloud.update(lastSuccessUtc="2026-12-21T06:02:00Z")
        self.receive("syncStatus", dict(sources=[cloud]))
        self.el("[data-plan=back]").click()
        self.assertTrue(self.el(".plan-slot").count())
        self.page.clock.fast_forward(180_000)
        self.assertFalse(self.el(".plan-slot").count())
        self.assertIn("устареть", self.el("#free-time").inner_text())
        cloud.update(authFailed=True)
        self.receive("syncStatus", dict(sources=[cloud]))
        self.assertFalse(self.el("[data-plan=refresh]").count())
        self.receive("syncStatus", dict(sources=[]))
        self.receive("state", dict(events=[], calendars=[CALENDAR], loadedFrom="2026-12-14T10:00",
                                   loadedTo="2026-12-21T15:00"))
        self.assertFalse(self.el(".plan-slot").count())

    def test_inbox_opens_distant_hidden_meeting_and_keeps_explicit_confirmation(self):
        invitation = dict(MEETING, id="far", subject="Обзор", startLocal="2027-01-20T12:00:00",
                          endLocal="2027-01-20T13:00:00", conflicts=[dict(calendarId="private", subject="Личное")])
        data = dict(inbox=[invitation], calendars=[dict(CALENDAR, pending=1)])
        self.receive("settings", dict(inspectorPinned=False, hidden=["private", CALENDAR["id"]]))
        self.receive("state", dict(data, events=[], shownDate="2026-12-21"))
        self.assertEqual("1", self.el("#inbox-count").inner_text())
        self.el("#open-inbox").click()
        self.assertIn("скрытом календаре", self.el(".invitation").inner_text())
        self.assertNotIn("Личное", self.el(".invitation").inner_text())
        self.el(".invitation").click()
        self.assertEqual("2027-01-20", self.sent("selectDay")[-1]["date"])
        self.assertFalse(self.el(".insp-title").count())
        self.receive("state", dict(data, events=[invitation], shownDate="2027-01-20"))
        self.assertEqual("Обзор", self.el(".insp-title").inner_text())
        self.assertTrue(self.el("#events .selected").count())
        self.assertFalse(self.sent("respond") or self.sent("saveSettings"))
        self.el("#my-status").click()
        self.el("#status-menu [data-response=accepted]").click()
        self.assertFalse(self.sent("respond"))
        self.invitation_details(invitation)
        self.el("#notify-no").click()
        self.assertFalse(self.sent("respond")[0]["notify"])
        self.el("[data-plan=inbox]").click()
        self.assertFalse(self.el("#events .ev").count())
        self.receive("state", dict(inbox=[], calendars=[CALENDAR], events=[], shownDate="2027-01-20"))
        self.assertIn("Нет приглашений", self.el("#day-overview").inner_text())
        self.assertEqual("", self.el("#inbox-count").text_content())

    def test_open_notification_preserves_draft_then_selects_meeting(self):
        self.new_event()
        self.receive("focusEvent", MEETING)
        self.assertEqual("Черновик", self.el("#new-subject").input_value())
        self.el("#new-cancel").click()
        self.receive("focusEvent", MEETING)
        self.assertEqual("Совещание", self.el(".insp-title").inner_text())
        self.assertFalse(self.sent("createEvent") or self.sent("respond"))

    def test_notification_preview_and_saved_settings_without_account_changes(self):
        self.receive("accounts", {})
        self.el(".settings-nav [data-section=notifications]").click()
        self.assertEqual("wincal", self.el("#notification-mode").input_value())
        self.assertEqual("bottom-left", self.el("#notification-corner").input_value())
        self.assertEqual("active", self.el("#notification-monitor").input_value())
        self.assertEqual("30", self.el("#notification-seconds").input_value())
        self.el("#notification-corner").select_option("top-left")
        self.el("#notification-monitor").select_option("pointer")
        self.el("#notification-seconds").select_option("0")
        self.el("#notification-sound").uncheck()
        options = self.sent("saveSettings")[-1]
        self.assertEqual("top-left", options["notificationCorner"])
        self.assertEqual("pointer", options["notificationMonitor"])
        self.assertEqual(0, options["notificationSeconds"])
        self.assertFalse(options["notificationSound"])
        self.el("#notification-preview").click()
        self.assertEqual([None], self.sent("previewNotification"))
        self.assertFalse(self.sent("saveAccounts") or self.sent("createEvent") or self.sent("localReminder"))
        self.el("#notification-mode").select_option("windows")
        self.assertFalse(self.el("#notification-preview").is_visible())
        self.assertEqual("windows", self.sent("saveSettings")[-1]["notificationMode"])
        self.el("#acc-cancel").click()
        self.receive("settings", options)
        self.receive("accounts", {})
        self.el(".settings-nav [data-section=notifications]").click()
        self.assertTrue(self.el("#notification-preview").is_visible())
        self.assertEqual("top-left", self.el("#notification-corner").input_value())
        self.assertFalse(self.el("#notification-sound").is_checked())

    def test_sync_first_failure_delay_recovery_and_auth(self):
        exchange = dict(group="Exchange", lastSuccessUtc="2026-12-21T06:02:00Z")
        apple = dict(group="iCloud")
        cloud = self.el('[data-source="iCloud"]')
        work = self.el('[data-source="Exchange"]')
        self.receive("syncStatus", dict(sources=[exchange, apple]))
        self.assertEqual("Загрузка…", cloud.inner_text())
        apple.update(failed=True)
        self.receive("syncStatus", dict(sources=[exchange, apple]))
        self.assertEqual("Нет данных", cloud.inner_text())
        apple.update(lastSuccessUtc="2026-12-21T06:00:00Z")
        self.receive("syncStatus", dict(sources=[exchange, apple]))
        self.assertEqual("10:00", cloud.inner_text())
        self.page.clock.fast_forward(60_000)
        self.assertEqual("Задержка 3 мин", cloud.inner_text())
        self.assertEqual("10:02", work.inner_text())
        self.assertTrue(self.el("#toggle-sidebar.sync-warning").count())
        apple.update(lastSuccessUtc="2026-12-21T06:03:00Z", failed=False)
        self.receive("syncStatus", dict(sources=[exchange, apple]))
        self.assertFalse(self.el("#toggle-sidebar.sync-warning").count())
        self.assertEqual("10:03", cloud.inner_text())
        exchange.update(failed=True, authFailed=True)
        self.receive("syncStatus", dict(sources=[exchange, apple]))
        self.assertEqual("Ошибка входа", work.inner_text())


if __name__ == "__main__":
    unittest.main()
